using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Profiles;

/// <summary>
/// Write-only domain service for profile data operations. Persists profiles, applies write
/// side-effects (cache invalidation, V4 decomposition), and broadcasts changes.
/// </summary>
public interface IProfileWriteService
{
    /// <summary>
    /// Create new profiles with side-effects (cache invalidation, V4 decomposition, event broadcast).
    /// A profile whose id resolves to a stored document (<see cref="IProfileProjectionService.ResolveDocumentIdsAsync"/>)
    /// replaces it through <see cref="V4.IProfileDecomposer.ReplaceBatchAsync"/>: the stores it no longer
    /// carries are deleted, and it is stored under that document's id. A profile sent with <c>isValid: false</c>
    /// is stored deleted, or deletes the live document its id names.
    /// </summary>
    /// <returns>
    /// Every profile given but those with no store to write (<c>ProfileDecomposer.CarriesWritableStore</c>) whose
    /// <c>isValid</c> is not false, which are not written, announced or echoed. Each carries its assigned ID, which is
    /// the stored document's when it resolved to one. A document the user had deleted is echoed whatever stores it
    /// carries, is not written, announced or allowed to claim the default, and counts in
    /// <see cref="BulkWrite{TRecord}.SkippedDeleted"/>.
    /// </returns>
    Task<BulkWrite<Profile>> CreateProfilesAsync(
        IEnumerable<Profile> profiles,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="CreateProfilesAsync(IEnumerable{Profile}, CancellationToken)"/> for
    /// documents that name their stored document by its own id, stamping their remote-control fields as
    /// <paramref name="stamp"/> says: a document sent under the id a stored one was served as is not resolved to it.
    /// </summary>
    Task<BulkWrite<Profile>> ReplaceProfilesAsync(
        IEnumerable<Profile> profiles,
        RemoteControlStamp stamp,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replace the profile document <paramref name="id"/> resolves to through
    /// <see cref="IProfileProjectionService.ResolveDocumentIdsAsync"/> (a deleted document served under it included)
    /// with <paramref name="profile"/>, inserting it under <paramref name="id"/> when none is stored, through
    /// <see cref="V4.IProfileDecomposer.ReplaceBatchAsync"/>.
    /// </summary>
    /// <param name="profile">Updated profile data</param>
    /// <returns>
    /// The saved profile with the document read back after it. A document sent with <c>isValid: false</c> is
    /// settled as a create settles it: the stored one is deleted, and the delete is published and announced.
    /// <see cref="ProfileUpdate.NothingToWrite"/> when the document carries no store to write, which writes,
    /// publishes and announces nothing. Null when a user had deleted every store of that document and none was rewritten.
    /// </returns>
    Task<ProfileUpdate?> UpdateProfileAsync(
        string id,
        Profile profile,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delete a profile with side-effects (cache invalidation, V4 decomposition, event broadcast),
    /// resolving <paramref name="id"/> through <see cref="IProfileProjectionService.ResolveDocumentIdsAsync"/>
    /// and deleting through <see cref="V4.IProfileDecomposer.DeleteDocumentAsync"/>.
    /// </summary>
    /// <returns>True if deleted successfully, false otherwise</returns>
    Task<bool> DeleteProfileAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete every profile document except the newest <paramref name="keep"/>, ranked by
    /// <see cref="V4.Repositories.ITherapySettingsRepository.GetDocumentIdsAsync"/>.
    /// </summary>
    /// <returns>The number of profile documents deleted.</returns>
    Task<int> PruneProfilesAsync(int keep, CancellationToken cancellationToken = default);
}
