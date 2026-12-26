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

    /// <summary>The foods of <paramref name="type"/>, ordered by name.</summary>
    Task<IEnumerable<Food>> GetFoodByTypeAsync(
        string type,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// A page of the foods <paramref name="findQuery"/>, a legacy find read through
    /// <see cref="Nocturne.Core.Models.Queries.FindQuery"/>, selects, of <paramref name="type"/> only when it is
    /// given, ordered by name, descending when <paramref name="reverseResults"/> is <c>true</c>.
    /// </summary>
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
    Task<ModifiedSincePage<Food>> GetFoodModifiedSinceAsync(
        long cursorMills,
        int limit,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Create multiple food entries. Foods of one batch that share an id are one food, the last posted;
    /// each is answered as that food. An import (<see cref="WriteOrigin.Backfill"/>) is not announced to clients.
    /// A connector's write leaves a food a person deleted deleted, and answers it with <c>isValid: false</c>.
    /// </summary>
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
    /// <c>isValid: false</c>. <see cref="CreateFoodAsync"/> of the same id restores the row, unless a person deleted it and a connector writes.
    /// </summary>
    /// <returns>The foods as stored, in order.</returns>
    Task<IReadOnlyList<Food>> StoreDeletedAsync(
        IReadOnlyCollection<Food> foods,
        CancellationToken cancellationToken = default
    );

    /// <returns>The updated food entry, or null if not found</returns>
    Task<Food?> UpdateFoodAsync(
        string id,
        Food food,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes the food <paramref name="id"/> names. An import (<see cref="WriteOrigin.Backfill"/>) is not
    /// announced to clients.
    /// </summary>
    /// <returns>True if deleted, false if not found</returns>
    Task<bool> DeleteFoodAsync(string id, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>The deleted foods <paramref name="id"/> names, under any key a read by id resolves.</summary>
    Task<IReadOnlyList<StoredTombstone>> GetFoodTombstonesAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Deletes the food entries a legacy <c>find</c>, in either wire form, selects.</summary>
    /// <exception cref="ArgumentException">
    /// The find has no condition, or names a field or operator the food collection cannot filter on.
    /// </exception>
    /// <returns>Number of food entries deleted</returns>
    Task<long> BulkDeleteFoodAsync(string? find, CancellationToken cancellationToken = default);

    /// <summary>
    /// Count the foods <see cref="GetFoodWithAdvancedFilterAsync"/> pages through for the same
    /// <paramref name="findQuery"/> and <paramref name="type"/>.
    /// </summary>
    Task<long> CountFoodAsync(
        string? findQuery = null,
        string? type = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Foods whose name, category or subcategory contains <paramref name="text"/>, ignoring case, or every food
    /// when it is null or empty, ordered by name. This is the V4 free-text search, distinct from the legacy
    /// <c>find</c> syntax.
    /// </summary>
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
