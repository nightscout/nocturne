using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Profiles;

/// <summary>What <see cref="IProfileWriteService.UpdateProfileAsync"/> saved.</summary>
/// <param name="Saved">The profile as saved, which a client echoes.</param>
/// <param name="ReadBack">
/// The document as a read now serves it, which the write read to announce it; null when it could not be read back.
/// </param>
public sealed record ProfileUpdate(Profile Saved, Profile? ReadBack);
