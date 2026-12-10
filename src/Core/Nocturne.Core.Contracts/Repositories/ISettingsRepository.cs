using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// Repository port for <see cref="Settings"/> domain operations.
/// </summary>
/// <seealso cref="Settings"/>
public interface ISettingsRepository
{
    /// <returns>Collection of all settings entries</returns>
    Task<IEnumerable<Settings>> GetSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get settings entries with advanced filtering options
    /// </summary>
    /// <param name="count">Maximum number of settings entries to return</param>
    /// <param name="skip">Number of settings entries to skip</param>
    /// <param name="reverseResults">Whether to reverse the order of results</param>
    /// <returns>Collection of settings entries matching the filter</returns>
    Task<IEnumerable<Settings>> GetSettingsWithAdvancedFilterAsync(
        int count = 10,
        int skip = 0,
        string? findQuery = null,
        bool reverseResults = false,
        CancellationToken cancellationToken = default
    );

    /// <returns>The settings entry if found, null otherwise</returns>
    Task<Settings?> GetSettingsByIdAsync(string id, CancellationToken cancellationToken = default);

    /// <returns>The settings entry if found, null otherwise</returns>
    Task<Settings?> GetSettingsByKeyAsync(
        string key,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Create multiple settings entries
    /// </summary>
    /// <param name="settings">The settings entries to create</param>
    /// <returns>Collection of created settings entries</returns>
    Task<IEnumerable<Settings>> CreateSettingsAsync(
        IEnumerable<Settings> settings,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Store <paramref name="settings"/> as the document <paramref name="id"/> addresses: replace
    /// it when one is stored, keeping its key and <c>srvCreated</c>, or insert it under
    /// <paramref name="id"/> as its key. The v3 UPDATE (PUT) semantics.
    /// </summary>
    /// <param name="id">A legacy id, row GUID, or key; a new document takes it as its key</param>
    /// <param name="settings">The whole document, with <c>srvModified</c> set</param>
    /// <returns>What the PUT did; a deleted document is left as it is</returns>
    Task<SettingsPutOutcome> PutSettingsAsync(
        string id,
        Settings settings,
        CancellationToken cancellationToken = default
    );

    /// <param name="settings">The updated settings data</param>
    /// <returns>The updated settings entry, or null if not found</returns>
    Task<Settings?> UpdateSettingsAsync(
        string id,
        Settings settings,
        CancellationToken cancellationToken = default
    );

    /// <returns>True if a live document was deleted, false if none was found</returns>
    Task<bool> DeleteSettingsAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>The deleted document <paramref name="id"/> names, as a tombstone.</summary>
    /// <param name="id">A legacy id, row GUID, or key</param>
    /// <param name="cancellationToken">The cancellation token</param>
    Task<IReadOnlyList<StoredTombstone>> GetSettingsTombstonesAsync(
        string id,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The documents written or deleted after <paramref name="cursorMills"/>, oldest first, deleted
    /// ones with <c>isValid: false</c>: the v3 settings history.
    /// </summary>
    /// <param name="cursorMills">The <c>srvModified</c> a client last saw, in Unix milliseconds</param>
    /// <param name="limit">The page size</param>
    /// <param name="cancellationToken">The cancellation token</param>
    Task<ModifiedSincePage<Settings>> GetSettingsModifiedSinceAsync(
        long cursorMills,
        int limit,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Count settings entries with optional filtering
    /// </summary>
    /// <param name="findQuery">Optional query filter</param>
    /// <returns>Number of settings entries matching the filter</returns>
    Task<long> CountSettingsAsync(
        string? findQuery = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>What a v3 settings PUT did.</summary>
public enum SettingsPutOutcome
{
    /// <summary>No document had the identifier, so one was inserted under it.</summary>
    Inserted,

    /// <summary>The live document was replaced.</summary>
    Replaced,

    /// <summary>The document is deleted, so nothing was written.</summary>
    Deleted,
}
