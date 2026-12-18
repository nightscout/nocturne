using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Profiles;

/// <summary>What <see cref="IProfileWriteService.UpdateProfileAsync"/> saved.</summary>
/// <param name="Saved">The profile as saved, which a client echoes.</param>
/// <param name="ReadBack">
/// The document as a read now serves it, which the write read to announce it; null when it could not be read back.
/// </param>
/// <param name="NothingToWrite">
/// The document carries no store to write, so nothing was written, published or announced.
/// </param>
public sealed record ProfileUpdate(Profile Saved, Profile? ReadBack, bool NothingToWrite = false)
{
    /// <summary>What a client is told when <see cref="NothingToWrite"/>.</summary>
    public const string NothingToWriteMessage = "Profile store must name at least one profile";
}
