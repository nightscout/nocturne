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
    /// A profile sent with <c>isValid: false</c> is stored deleted, or deletes the live document its id names.
    /// </summary>
    /// <returns>
    /// Every profile given, each with its assigned ID. A document the user had deleted is not written, announced or
    /// allowed to claim the default, and counts in <see cref="BulkWrite{TRecord}.SkippedDeleted"/>.
    /// </returns>
    Task<BulkWrite<Profile>> CreateProfilesAsync(
        IEnumerable<Profile> profiles,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="CreateProfilesAsync(IEnumerable{Profile}, CancellationToken)"/> for
    /// documents that are whole, stamping their remote-control fields as <paramref name="stamp"/> says,
    /// each replacing the stored document of its id through
    /// <see cref="V4.IProfileDecomposer.ReplaceBatchAsync"/>: the stores a document no longer carries are
    /// deleted.
    /// </summary>
    Task<BulkWrite<Profile>> ReplaceProfilesAsync(
        IEnumerable<Profile> profiles,
        RemoteControlStamp stamp,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replace the profile document <paramref name="id"/> resolves to through
    /// <see cref="IProfileProjectionService.ResolveDocumentIdAsync"/> with <paramref name="profile"/>,
    /// inserting it under <paramref name="id"/> when none is stored, through
    /// <see cref="V4.IProfileDecomposer.ReplaceDocumentAsync"/>.
    /// </summary>
    /// <param name="profile">Updated profile data</param>
    /// <returns>The saved profile with the document read back after it, or null when a user had deleted that document and it was not rewritten</returns>
    Task<ProfileUpdate?> UpdateProfileAsync(
        string id,
        Profile profile,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delete a profile with side-effects (cache invalidation, V4 decomposition, event broadcast),
    /// resolving <paramref name="id"/> through <see cref="IProfileProjectionService.ResolveDocumentIdAsync"/>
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
