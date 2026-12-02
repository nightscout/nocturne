namespace Nocturne.Core.Models.Authorization;

/// <summary>Where a remote account (<see cref="SubjectKind.Remote"/>) comes from.</summary>
/// <param name="PeerId">Its home server.</param>
/// <param name="HomeServer">The home server's address, <c>https://host[:port]</c>.</param>
/// <param name="RemoteSubjectId">Its id on its home server.</param>
public sealed record RemoteAccount(Guid PeerId, string HomeServer, Guid RemoteSubjectId)
{
    /// <summary>The longest name an account is made under: the width of a subject's name.</summary>
    public const int MaxNameLength = 255;
}
