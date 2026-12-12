using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Writes the <see cref="RemoteControlRegistration"/>s, and announces each write as an update of the
/// current profile document, which serves the newest registration
/// (<see cref="ProfileProjectionService"/>): a follower watching profiles refetches and reads the new token.
/// </summary>
public sealed class RemoteControlRegistrations(
    IRemoteControlRegistrationRepository registrations,
    IProfileProjectionService profiles,
    IRecordChangePublisher changes,
    ILogger<RemoteControlRegistrations> logger) : IRemoteControlRegistrationPurge
{
    public Task<IReadOnlyList<RemoteControlRegistration>> GetAllAsync(CancellationToken ct) =>
        registrations.GetAllAsync(ct);

    public Task<RemoteControlRegistration?> GetAsync(string dataSource, CancellationToken ct) =>
        registrations.GetAsync(dataSource, ct);

    public async Task<RemoteControlRegistrationWrite> PutAsync(RemoteControlRegistration registration, CancellationToken ct)
    {
        var written = await registrations.PutAsync(registration, ct);
        await AnnounceAsync();
        return written;
    }

    /// <summary>Removes the registration of <paramref name="dataSource"/>; false when there was none.</summary>
    public async Task<bool> DeleteAsync(string dataSource, CancellationToken ct)
    {
        if (!await registrations.DeleteAsync(dataSource, ct))
            return false;

        await AnnounceAsync();
        return true;
    }

    /// <inheritdoc />
    public Task<bool> HoldsAsync(string source, CancellationToken ct) => registrations.HoldsAsync(source, ct);

    /// <inheritdoc />
    public async Task<int> PurgeAsync(RecordSelector selector, CancellationToken ct)
    {
        var removed = await registrations.DeleteAsync(selector, ct);
        if (removed > 0)
            await AnnounceAsync();
        return removed;
    }

    /// <summary>
    /// Publishes the current document as updated. Uncancellable and never failing the write it follows, which
    /// has committed: neither a failed read nor a failed publish reaches the caller.
    /// </summary>
    private async Task AnnounceAsync()
    {
        Profile? current;
        try
        {
            current = await profiles.GetCurrentProfileAsync(CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The current profile could not be read to announce a remote-control registration");
            return;
        }

        if (current is null)
            return;

        try
        {
            await changes.PublishAsync(RecordsChanged.Of(WriteOrigin.Live, updated: [current]), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The write has committed: a follower that missed the announcement reads the change on its next poll.
            logger.LogError(ex, "A remote-control registration change could not be announced");
        }
    }
}

/// <summary>
/// The registrations a data-source delete removes with the source's records (<see cref="Connectors.DataSourceService"/>).
/// </summary>
public interface IRemoteControlRegistrationPurge
{
    /// <summary>Whether a registration belongs to <paramref name="source"/>, so a source holding nothing else is still found.</summary>
    Task<bool> HoldsAsync(string source, CancellationToken ct);

    /// <summary>Removes the registrations <paramref name="selector"/> names and announces the profile they were served on.</summary>
    Task<int> PurgeAsync(RecordSelector selector, CancellationToken ct);
}
