using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.Core.Contracts.Profiles;

/// <summary>
/// Reconstructs legacy <see cref="Profile"/> records from V4 schedule data for V1/V3 API backward compatibility.
/// </summary>
/// <remarks>
/// This is the read-side projection that queries <see cref="Models.V4.TherapySettings"/> and its sibling
/// schedule repositories (<see cref="Models.V4.BasalSchedule"/>, <see cref="Models.V4.CarbRatioSchedule"/>,
/// <see cref="Models.V4.SensitivitySchedule"/>, <see cref="Models.V4.TargetRangeSchedule"/>) and assembles
/// them into the monolithic <see cref="Profile"/> shape expected by legacy Nightscout clients.
/// </remarks>
public interface IProfileProjectionService
{
    /// <summary>
    /// The newest stored profile document, as <see cref="GetProfilesAsync"/> ranks them.
    /// </summary>
    /// <returns>The newest profile document, or <c>null</c> when none is stored.</returns>
    Task<Profile?> GetCurrentProfileAsync(CancellationToken ct = default);

    /// <summary>
    /// The profile document a tenant with schedules and no stored document is served: assembled from the
    /// schedules, under one id derived from the tenant, with nothing a schedule does not hold. Nothing is stored.
    /// </summary>
    /// <returns>The document, or <c>null</c> when any document is stored or there is no schedule.</returns>
    Task<Profile?> GetProjectedProfileAsync(CancellationToken ct = default);

    /// <summary>
    /// The whole stored profile document <paramref name="id"/> resolves to as <see cref="ResolveDocumentIdsAsync"/> resolves it.
    /// </summary>
    /// <param name="id">Legacy MongoDB ObjectId or GUID identifier.</param>
    /// <returns>The matching profile, or <c>null</c> if not found.</returns>
    Task<Profile?> GetProfileByIdAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetProfileByIdAsync"/> for each of <paramref name="ids"/>, keyed by the id asked for; an id
    /// nothing stored answers to is left out. The documents are assembled together, and the newest document is
    /// ranked once for the batch, so a batch costs no more queries than one document.
    /// </summary>
    Task<IReadOnlyDictionary<string, Profile>> GetProfilesByIdAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetProfileByIdAsync"/> as the document's rows store it, without the remote-control registration
    /// a read serves on the newest document: for a path that writes back what it read, which would otherwise
    /// copy the registration into the rows, where its delete does not reach.
    /// </summary>
    Task<Profile?> GetStoredProfileByIdAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetStoredProfileByIdAsync"/> for each of <paramref name="ids"/>, resolved and read in the
    /// batches <see cref="GetProfilesByIdAsync"/> reads them in.
    /// </summary>
    /// <returns>The documents keyed by the id asked for; an id that names none is absent.</returns>
    Task<IReadOnlyDictionary<string, Profile>> GetStoredProfilesByIdAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// The deleted therapy settings rows of the profile document <paramref name="id"/> names: its own
    /// rows, or a row's own key.
    /// </summary>
    Task<IReadOnlyList<StoredTombstone>> GetProfileTombstonesAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The id of the profile document each of <paramref name="ids"/> names for a write: the stored one a row's
    /// legacy or own id, a document id, or the <see cref="MongoObjectId.Coerce"/> form v3 serves it under answers to,
    /// else the deleted one served under that form. A read resolves a stored document the same way, so a read
    /// and a write reach one document, and a write under the id a deleted document was served as reaches the deleted one.
    /// </summary>
    /// <remarks>
    /// The ids stored under their own document id are read in one query, and a deleted document is looked up once
    /// for the whole batch. Each other id costs its own lookups.
    /// </remarks>
    /// <returns>The document ids keyed by the id asked for; an id nothing stored or deleted answers to is absent.</returns>
    Task<IReadOnlyDictionary<string, string>> ResolveDocumentIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// A page of the stored profile documents, each carrying every one of its stores: newest first
    /// when <paramref name="descending"/> is <c>true</c>, otherwise oldest first, the page cut from
    /// that order.
    /// </summary>
    /// <param name="count">Maximum number of documents to return.</param>
    /// <param name="skip">Number of documents to skip.</param>
    /// <param name="descending">Whether the newest document comes first.</param>
    Task<IEnumerable<Profile>> GetProfilesAsync(int count = 10, int skip = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetProfilesAsync"/> as the documents' rows store them, without the remote-control registration
    /// (<see cref="GetStoredProfileByIdAsync"/>).
    /// </summary>
    Task<IEnumerable<Profile>> GetStoredProfilesAsync(
        int count = 10, int skip = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>
    /// Profiles whose <c>srvModified</c> — the newest write stamp among the therapy settings and the
    /// schedules they are assembled from — falls after <paramref name="cursorMills"/>, oldest first,
    /// for the v3 <c>history/{lastModified}</c> endpoint. AAPS activates the last profile of a page,
    /// so another order switches the profile a user has active.
    /// </summary>
    /// <param name="cursorMills">The client's cursor, in Unix milliseconds.</param>
    /// <param name="limit">The page size; a page may exceed it to finish its last millisecond.</param>
    Task<ModifiedSincePage<Profile>> GetProfilesModifiedSinceAsync(
        long cursorMills, int limit, CancellationToken ct = default);

    /// <summary>
    /// The number of stored profile documents <see cref="GetProfilesAsync"/> pages through.
    /// </summary>
    /// <param name="find">Optional filter string (reserved for future use).</param>
    Task<long> CountProfilesAsync(string? find = null, CancellationToken ct = default);
}
