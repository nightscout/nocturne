using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// The accounts this server keeps for people whose account is on another server
/// (<see cref="SubjectKind.Remote"/>): the one place such an account is made, and where a peer's
/// person is matched to theirs.
/// </summary>
/// <remarks>
/// Every method runs on a platform context. An account is found by its home server and its id
/// there and by nothing else; a name is taken once, when the account is made.
/// </remarks>
public interface IRemoteAccountRepository
{
    /// <summary>
    /// The account of the person <paramref name="remoteSubjectId"/> of <paramref name="peerId"/>;
    /// null when they have none here.
    /// </summary>
    Task<Guid?> FindAsync(Guid peerId, Guid remoteSubjectId, CancellationToken ct);

    /// <summary>
    /// The account of the person <paramref name="remoteSubjectId"/> of <paramref name="peerId"/>,
    /// made under <paramref name="name"/> when they have none. An account they already have keeps
    /// its name.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is empty or longer than <see cref="RemoteAccount.MaxNameLength"/>.
    /// </exception>
    /// <exception cref="RemoteAccountConflictException">
    /// The person is named by a home row that belongs to an account of this server.
    /// </exception>
    Task<Guid> FindOrCreateAsync(Guid peerId, Guid remoteSubjectId, string name, CancellationToken ct);

    /// <summary>The home of each of <paramref name="subjectIds"/> that is a remote account.</summary>
    Task<IReadOnlyDictionary<Guid, RemoteAccount>> GetHomesAsync(
        IReadOnlyCollection<Guid> subjectIds, CancellationToken ct);
}
