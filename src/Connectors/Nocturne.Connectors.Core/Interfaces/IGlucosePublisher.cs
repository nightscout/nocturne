using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Connectors.Core.Interfaces;

public interface IGlucosePublisher
{
    Task<bool> PublishEntriesAsync(
        IEnumerable<Entry> entries,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes entries a source may already have delivered: one never stored is created, and one the
    /// source has changed since it was stored is written again, which deletes it when the source now
    /// marks it <c>isValid: false</c>. An edit made in Nocturne stays until the source changes the
    /// entry, and nothing the user deleted comes back.
    /// </summary>
    /// <returns>How many were written, or null when the write failed.</returns>
    Task<int?> PublishRecentEntriesAsync(
        IEnumerable<Entry> entries,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The legacy ids of the readings <paramref name="source"/> has stored with a time in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredEntryIdsAsync(
        string source,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.V4.Repositories.ISensorGlucoseRepository.GetHeldTimesAsync"/>
    Task<IReadOnlyList<DateTime>> GetHeldSensorGlucoseTimesAsync(
        string source,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes <paramref name="source"/>'s readings under <paramref name="legacyIds"/> as a system sweep,
    /// so the source can publish them again should they reappear. Other sources' readings are left alone.
    /// </summary>
    /// <returns>How many readings were deleted.</returns>
    Task<int> DeleteEntriesAsync(
        string source,
        IReadOnlySet<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.V4.Repositories.ILegacyKeyedRepository{T}.GetHeldLegacyIdsAsync"/>
    Task<HeldLegacyIds> GetHeldSensorGlucoseIdsAsync(
        IReadOnlyCollection<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="DeleteEntriesAsync"/>, for the sensor readings alone. Only a <see cref="WriteOrigin.Live"/>
    /// delete is announced and sent on to Nightscout.
    /// </summary>
    /// <returns>How many readings were deleted. A failure of the store is thrown.</returns>
    Task<int> DeleteSensorGlucoseAsync(
        string source,
        IReadOnlySet<string> legacyIds,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    Task<bool> PublishSensorGlucoseAsync(
        IEnumerable<SensorGlucose> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <param name="source">The connector data source the records were written under.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<DateTime?> GetLatestEntryTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <param name="source">The connector data source the records were written under.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<DateTime?> GetLatestSensorGlucoseTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);
}
