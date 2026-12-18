using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// Repository port for <see cref="Food"/> domain operations.
/// </summary>
/// <seealso cref="Food"/>
/// <seealso cref="ITreatmentFoodRepository"/>
/// <seealso cref="IUserFoodFavoriteRepository"/>
public interface IFoodRepository
{
    /// <returns>Collection of all food entries</returns>
    Task<IEnumerable<Food>> GetFoodAsync(CancellationToken cancellationToken = default);

    /// <returns>The food entry if found, null otherwise</returns>
    Task<Food?> GetFoodByIdAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The foods with these UUIDs, in one query, keyed by UUID (a migrated food's <see cref="Food.Id"/>
    /// is its legacy id, not the UUID); an id no food has is left out.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, Food>> GetFoodsByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);

    /// <param name="type">The food type to filter by</param>
    /// <returns>Collection of food entries of the specified type</returns>
    Task<IEnumerable<Food>> GetFoodByTypeAsync(
        string type,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get food entries with advanced filtering options including type filter
    /// </summary>
    /// <param name="count">Maximum number of food entries to return</param>
    /// <param name="skip">Number of food entries to skip</param>
    /// <param name="findQuery">Optional legacy find, read through <see cref="Nocturne.Core.Models.Queries.FindQuery"/>.</param>
    /// <param name="type">Optional food type filter</param>
    /// <param name="reverseResults">Whether to reverse the order of results</param>
    /// <returns>Collection of food entries matching the filter</returns>
    Task<IEnumerable<Food>> GetFoodWithAdvancedFilterAsync(
        int count = 10,
        int skip = 0,
        string? findQuery = null,
        string? type = null,
        bool reverseResults = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Foods whose server write stamp falls after <paramref name="cursorMills"/>, oldest first, for
    /// the v3 <c>history/{lastModified}</c> endpoint. The page ends on a millisecond boundary, so it
    /// may exceed <paramref name="limit"/>.
    /// </summary>
    /// <param name="cursorMills">The client's cursor, in Unix milliseconds.</param>
    /// <param name="limit">The page size.</param>
    Task<ModifiedSincePage<Food>> GetFoodModifiedSinceAsync(
        long cursorMills,
        int limit,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Create multiple food entries. Foods of one batch that share an id are one food, the last posted;
    /// each is answered as that food.
    /// </summary>
    /// <param name="foods">The food entries to create</param>
    /// <param name="origin">Whether clients are told of the write: an import is not announced.</param>
    /// <returns>Collection of created food entries</returns>
    Task<IEnumerable<Food>> CreateFoodAsync(
        IEnumerable<Food> foods,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The ids among <paramref name="ids"/> a stored food was written under, each with whether that food
    /// is deleted.
    /// </summary>
    Task<IReadOnlyDictionary<string, bool>> GetStoredIdsAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stores <paramref name="foods"/> as rows already deleted, so only v3 history serves them, with
    /// <c>isValid: false</c>. <see cref="CreateFoodAsync"/> of the same id restores the row.
    /// </summary>
    /// <returns>The foods as stored, in order.</returns>
    Task<IReadOnlyList<Food>> StoreDeletedAsync(
        IReadOnlyCollection<Food> foods,
        CancellationToken cancellationToken = default
    );

    /// <param name="food">The updated food data</param>
    /// <returns>The updated food entry, or null if not found</returns>
    Task<Food?> UpdateFoodAsync(
        string id,
        Food food,
        CancellationToken cancellationToken = default
    );

    /// <param name="origin">Whether clients are told of the delete: an import is not announced.</param>
    /// <returns>True if deleted, false if not found</returns>
    Task<bool> DeleteFoodAsync(string id, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>The deleted foods <paramref name="id"/> names, under any key a read by id resolves.</summary>
    Task<IReadOnlyList<StoredTombstone>> GetFoodTombstonesAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the food entries a legacy <c>find</c> selects.
    /// </summary>
    /// <param name="find">The find, in either wire form. It must carry a condition.</param>
    /// <exception cref="ArgumentException">
    /// The find has no condition, or names a field or operator the food collection cannot filter on.
    /// </exception>
    /// <returns>Number of food entries deleted</returns>
    Task<long> BulkDeleteFoodAsync(string? find, CancellationToken cancellationToken = default);

    /// <summary>
    /// Count food entries with optional filtering including type filter
    /// </summary>
    /// <param name="findQuery">Optional legacy find, read through <see cref="Nocturne.Core.Models.Queries.FindQuery"/>.</param>
    /// <param name="type">Optional food type filter</param>
    /// <returns>Number of food entries matching the filter</returns>
    Task<long> CountFoodAsync(
        string? findQuery = null,
        string? type = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Foods whose name, category or subcategory contains <paramref name="text"/>, ignoring case, ordered by name.
    /// This is the V4 free-text search, distinct from the legacy <c>find</c> syntax.
    /// </summary>
    /// <param name="text">The text to look for; null or empty matches every food.</param>
    Task<IEnumerable<Food>> SearchFoodAsync(
        string? text,
        int count = 10,
        int skip = 0,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The key of the live food <paramref name="id"/> names, in any form <see cref="GetFoodByIdAsync"/>
    /// accepts. Null when no live food has it.
    /// </summary>
    Task<Guid?> ResolveFoodKeyAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The live catalog food <paramref name="reference"/> names: its UUID when it parses as one, otherwise
    /// its legacy ObjectId. Unlike <see cref="GetFoodByIdAsync"/> it does not match coerced v3 ids.
    /// </summary>
    Task<CatalogFoodPortion?> GetCatalogFoodAsync(
        string reference,
        CancellationToken cancellationToken = default
    );

    /// <summary>The live catalog food keyed by <paramref name="id"/>.</summary>
    Task<CatalogFoodPortion?> GetCatalogFoodAsync(
        Guid id,
        CancellationToken cancellationToken = default
    );
}
