namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The notification types each member of the tenant turned off in their bell.</summary>
public interface INotificationBellMuteRepository
{
    /// <summary>The wire types the member turned off in this tenant.</summary>
    Task<IReadOnlySet<string>> GetMutedTypesAsync(Guid subjectId, CancellationToken cancellationToken = default);

    /// <summary>Turns <paramref name="type"/> off in the member's bell, or back on.</summary>
    Task SetMutedAsync(Guid subjectId, string type, bool muted, CancellationToken cancellationToken = default);
}
