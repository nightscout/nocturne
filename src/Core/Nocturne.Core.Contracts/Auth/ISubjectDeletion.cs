using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Deletes a subject's account. Before the row goes, it stops, in every tenant the subject is a
/// member of, what they made there: the guest links, device credentials and member invites are
/// revoked or capped and the alert channels they added stop. The delete clears the maker of what
/// it leaves, so nothing could find those by their maker afterwards.
/// </summary>
public interface ISubjectDeletion
{
    /// <summary>
    /// Deletes <paramref name="subjectId"/> with what they made. The stop commits with the delete, so a
    /// refused delete stops nothing and a reader never sees what it stopped while the subject exists.
    /// </summary>
    /// <param name="subjectId">The subject to delete.</param>
    /// <param name="evenLastOwner">
    /// Refuses no last owner, removing every membership whatever role it carries, and names the
    /// tenants it left without an owner.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// <see cref="SubjectChange.Changed"/> when deleted, <see cref="SubjectChange.LastOwnerOf"/> naming
    /// the tenants when the subject is the last owner of any, <see cref="SubjectChange.LastManagerOf"/>
    /// naming the teams when the subject is the last manager of any with other members,
    /// <see cref="SubjectChange.LastActivePlatformAdmin"/> when it is the instance's last active
    /// platform admin, <see cref="SubjectChange.NotFound"/> when it does not exist or is a system subject.
    /// </returns>
    Task<SubjectDeletionOutcome> DeleteAsync(Guid subjectId, bool evenLastOwner, CancellationToken ct);

    /// <summary>
    /// Deletes <paramref name="subjectId"/> as <see cref="DeleteAsync"/> does, refusing a last owner, while their
    /// access request is waiting; <see cref="SubjectChange.NotFound"/> once it was decided.
    /// </summary>
    Task<SubjectDeletionOutcome> DeletePendingAsync(Guid subjectId, CancellationToken ct);
}
