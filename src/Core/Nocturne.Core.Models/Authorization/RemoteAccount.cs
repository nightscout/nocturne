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

/// <summary>
/// The person <see cref="RemoteSubjectId"/> of <see cref="PeerId"/> is already named by a home row
/// (<c>remote_accounts</c>) that belongs to <see cref="HeldBy"/>, an account of this server, so no remote
/// account can be made for them until an operator removes that row. No writer of this server makes
/// such a row.
/// </summary>
public sealed class RemoteAccountConflictException(Guid peerId, Guid remoteSubjectId, Guid heldBy)
    : InvalidOperationException(
        $"The person {remoteSubjectId} of peer {peerId} is named by the home row of {heldBy}, an account of this server.")
{
    public Guid PeerId { get; } = peerId;

    public Guid RemoteSubjectId { get; } = remoteSubjectId;

    public Guid HeldBy { get; } = heldBy;
}
