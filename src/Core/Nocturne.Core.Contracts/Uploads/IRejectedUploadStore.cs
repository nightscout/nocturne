using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Uploads;

/// <summary>
/// The current tenant's rejected uploads: records answered to their uploader but not stored.
/// </summary>
public interface IRejectedUploadStore
{
    /// <summary>
    /// Keeps <paramref name="upload"/>, or counts another occurrence of the one already kept under
    /// its record type and identity.
    /// </summary>
    /// <returns>Whether it was not already kept.</returns>
    Task<bool> UpsertAsync(RejectedUpload upload, CancellationToken ct = default);

    /// <summary>Most recently seen first.</summary>
    Task<PaginatedResponse<RejectedUpload>> GetAsync(int limit, int offset, CancellationToken ct = default);

    /// <summary>How many name one of <paramref name="names"/> as their connector, app or device.</summary>
    Task<int> CountNamingAsync(IReadOnlyCollection<string> names, CancellationToken ct = default);

    /// <returns>How many were removed.</returns>
    Task<int> DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
}

/// <summary>Why a record of a collection other than the treatments was refused, and who sent it.</summary>
/// <remarks>
/// It does not carry the record: whoever may read the rejected uploads need not be allowed to read glucose, sleep or
/// therapy records, and a profile holds the uploader's push token.
/// </remarks>
/// <param name="RecordType"><see cref="RejectedUpload.RecordType"/>.</param>
/// <param name="Reason">Why it cannot be stored, fit to show the client.</param>
/// <param name="Origin">The connector that fetched it, or null for an upload.</param>
/// <param name="App">The app that sent it, as the record names it.</param>
/// <param name="Device">The device that sent it, as the record names it.</param>
/// <param name="Document">
/// What names the document, for a type whose every refusal the owner is told of: a profile, since a therapy change
/// that is not stored must not pass as one more occurrence. Only its hash is kept.
/// </param>
public sealed record RefusedUpload(
    string RecordType, string Reason, string? Origin, string? App, string? Device, string? Document = null);

/// <summary>
/// Keeps refused records in the tenant's rejected uploads and tells the owner about new ones.
/// </summary>
public interface IRejectedUploadRecorder
{
    /// <summary>
    /// Records <paramref name="refused"/>, each on its own so one that cannot be kept does not lose
    /// the rest. Never throws for a failure to record: the write it reports on has been answered.
    /// </summary>
    Task RecordTreatmentsAsync(
        IReadOnlyList<BulkWriteRejection<Treatment>> refused, CancellationToken ct = default);

    /// <summary>
    /// Records the causes of <paramref name="refused"/>, one rejected upload for each that counts the records it refused,
    /// so an uploader that sends a new record every few minutes neither fills the list nor tells the owner again.
    /// Never throws, as <see cref="RecordTreatmentsAsync"/>.
    /// </summary>
    Task RecordAsync(IReadOnlyList<RefusedUpload> refused, CancellationToken ct = default);

    /// <summary>
    /// Removes the rejected uploads named by <paramref name="ids"/>, and the owner's notification
    /// when none are left.
    /// </summary>
    /// <returns>How many were removed.</returns>
    Task<int> ClearAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
}
