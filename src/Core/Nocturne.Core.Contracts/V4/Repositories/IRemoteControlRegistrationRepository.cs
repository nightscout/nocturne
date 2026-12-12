using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>The tenant's <see cref="RemoteControlRegistration"/>s, at most one per data source.</summary>
public interface IRemoteControlRegistrationRepository
{
    /// <summary>Every registration, the most recently written first.</summary>
    Task<IReadOnlyList<RemoteControlRegistration>> GetAllAsync(CancellationToken ct = default);

    Task<RemoteControlRegistration?> GetAsync(string dataSource, CancellationToken ct = default);

    /// <summary>The most recently written registration, which legacy profile reads serve.</summary>
    Task<RemoteControlRegistration?> GetNewestAsync(CancellationToken ct = default);

    /// <summary>
    /// When the registrations last changed, a delete included; null when none was ever written. A profile read
    /// is stamped modified no earlier.
    /// </summary>
    Task<DateTime?> GetLastChangedAsync(CancellationToken ct = default);

    /// <summary>
    /// What the most recently written registrations served (<see cref="Models.ProfileUploaderFields.EchoOf"/>), newest
    /// first, deleted ones included, so a read of one saved back is told from an upload after it has been replaced.
    /// </summary>
    Task<IReadOnlyList<RemoteControlEcho>> GetServedEchoesAsync(CancellationToken ct = default);

    /// <summary>Whether a registration's data source or device is <paramref name="source"/>, as a purge by source matches them.</summary>
    Task<bool> HoldsAsync(string source, CancellationToken ct = default);

    /// <summary>
    /// Replaces the registration of <see cref="RemoteControlRegistration.DataSource"/> with
    /// <paramref name="registration"/>, or adds it, and stamps it written now even when nothing in it changed, after
    /// every write committed before it (<see cref="GetLastChangedAsync"/>).
    /// </summary>
    Task<RemoteControlRegistrationWrite> PutAsync(RemoteControlRegistration registration, CancellationToken ct = default);

    /// <summary>Removes the registration of <paramref name="dataSource"/>; false when there was none.</summary>
    Task<bool> DeleteAsync(string dataSource, CancellationToken ct = default);

    /// <summary>
    /// Removes the registrations <paramref name="selector"/> names: by data source or device, or by the
    /// credential that last wrote them. Returns how many were removed.
    /// </summary>
    Task<int> DeleteAsync(RecordSelector selector, CancellationToken ct = default);
}

/// <summary>A registration as stored, and whether the write added it rather than replacing one.</summary>
public sealed record RemoteControlRegistrationWrite(RemoteControlRegistration Registration, bool Created);
