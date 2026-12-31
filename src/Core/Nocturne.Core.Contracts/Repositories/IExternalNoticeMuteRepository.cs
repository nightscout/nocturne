namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The senders outside Nocturne that members of the tenant muted.</summary>
public interface IExternalNoticeMuteRepository
{
    /// <summary>The senders the member muted in this tenant.</summary>
    Task<IReadOnlySet<(string SenderKind, string SenderId)>> GetMutedSendersAsync(
        Guid subjectId, CancellationToken cancellationToken = default);

    /// <summary>The members of this tenant who muted the sender.</summary>
    Task<IReadOnlySet<Guid>> GetMembersWhoMutedAsync(
        string senderKind, string senderId, CancellationToken cancellationToken = default);

    /// <summary>Mutes the sender for the member, or ends the mute.</summary>
    Task SetMutedAsync(
        Guid subjectId, string senderKind, string senderId, bool muted, CancellationToken cancellationToken = default);
}
