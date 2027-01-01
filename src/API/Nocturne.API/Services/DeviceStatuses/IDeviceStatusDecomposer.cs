using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.DeviceStatuses;

/// <summary>
/// Decomposes a legacy DeviceStatus record into typed v4 snapshot tables.
/// </summary>
internal interface IDeviceStatusDecomposer
{
    /// <summary>
    /// Replaces the stored device status <paramref name="storedId"/> resolves to with
    /// <paramref name="deviceStatus"/>, as a legacy v3 PUT replaces the whole document: each section
    /// it carries rewrites the stored snapshot in place, and each section it omits is removed.
    /// </summary>
    /// <param name="storedId">The id the stored status projects under: its legacy id, or its anchoring
    /// snapshot's uuid when it has none.</param>
    /// <param name="deviceStatus">The replacement document. Its id is set to the legacy id the group is
    /// written under.</param>
    /// <param name="origin">Write classification, as for <see cref="DecomposeBatchAsync"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="anchorId">The <see cref="DeviceStatus.AnchorId"/> of the stored status, when the caller read it.
    /// It alone then names the status.</param>
    /// <returns>The decomposition, or <see langword="null"/> when nothing is stored under
    /// <paramref name="storedId"/>.</returns>
    Task<DeviceStatusDecomposition?> ReplaceAsync(
        string storedId, DeviceStatus deviceStatus, WriteOrigin origin, CancellationToken ct = default,
        Guid? anchorId = null);

    /// <summary>
    /// Gives each of the uploaded <paramref name="statuses"/> whose id is the ObjectId a stored text id is served as
    /// (<see cref="MongoObjectId.Coerce"/>) that stored id, so a client that sends back a status it read writes onto it.
    /// A re-send carries the time of the status it read, so only ids stored about that time are hashed.
    /// </summary>
    Task SettleServedIdsAsync(IReadOnlyList<DeviceStatus> statuses, CancellationToken ct = default);

    /// <summary>
    /// Whether decomposing <paramref name="deviceStatus"/> stores an APS, pump or uploader snapshot,
    /// the rows that hold a device status under its legacy id. A status carrying none of them leaves
    /// nothing a later lookup by id can find.
    /// </summary>
    bool HasLegacyKeyedSnapshot(DeviceStatus deviceStatus);

    /// <summary>
    /// Extracts APS, pump and uploader snapshots, extras and override and pump-mode spans from the
    /// statuses and persists them to v4 tables, idempotently via legacy-id matching, in a fixed number
    /// of queries whatever the batch's size. A single status is a batch of one.
    /// </summary>
    /// <param name="statuses">The legacy device statuses to decompose.</param>
    /// <param name="source">Connector data source to stamp on the decomposed snapshots, or
    /// <c>null</c> for direct v1/v3 uploads with no connector origin.</param>
    /// <param name="origin">Write classification used by the repository chokepoint to decide whether
    /// to broadcast (live) or stay silent (backfill).</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="into">The decomposition to fill as each write commits, for a caller that must know
    /// what committed when the batch throws part-way.</param>
    Task<DeviceStatusDecomposition> DecomposeBatchAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, WriteOrigin origin, CancellationToken ct = default,
        DeviceStatusDecomposition? into = null);

    /// <summary>
    /// Inserts the snapshots <paramref name="statuses"/> decompose into when none of them is stored yet, built and
    /// attributed to devices as <see cref="DecomposeBatchAsync"/> builds them, each status under a fresh correlation
    /// id, with one <see cref="WriteOrigin.Backfill"/> bulk create a table. The inserted APS snapshots are stamped
    /// closed-loop, and the extras and sensor state reports of the statuses whose snapshots were inserted follow.
    /// The pump-mode spans are not folded: the caller replays them (<see cref="ReplayPumpModesAsync"/>).
    /// </summary>
    /// <returns>The time and id of each pump snapshot inserted.</returns>
    /// <exception cref="ArgumentException">
    /// A status carries an override or was sent with <c>isValid: false</c>, which settle against stored rows.
    /// </exception>
    Task<IReadOnlyList<(DateTime At, Guid Id)>> ImportSeededAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.PumpSuspensionWindowStartAsync"/>
    Task<DateTime> PumpSuspensionWindowStartAsync(DateTime from, DateTime through, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.GetPumpSuspensionInputsAsync"/>
    Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.ReplayPumpModesAsync"/>
    Task<IReadOnlySet<string>> ReplayPumpModesAsync(
        IReadOnlyCollection<Guid> snapshotIds, WriteOrigin origin, bool moveEndsWithStarts = false,
        Nocturne.Core.Contracts.Repositories.PumpFoldSpans? rebuilt = null, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.GetPumpModeTransitionsAsync"/>
    Task<IReadOnlySet<Guid>> GetPumpModeTransitionsAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.FindFirstMisdatedCareLinkClockAsync"/>
    Task<(DateTime At, TimeSpan Offset)?> FindFirstMisdatedCareLinkClockAsync(CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.CorrectCareLinkClocksAsync"/>
    Task<((DateTime At, Guid Id)? Last, int Written)> CorrectCareLinkClocksAsync((DateTime At, Guid Id)? after, int count, CancellationToken ct = default);

    /// <summary>
    /// Deletes every v4 record of the stored device status <paramref name="storedId"/> resolves to:
    /// its snapshots, extras and the override stored under its key.
    /// </summary>
    /// <param name="storedId">The id the stored status projects under: its legacy id, or its anchoring
    /// snapshot's uuid when it has none.</param>
    /// <param name="origin">Write classification, as for <see cref="DecomposeBatchAsync"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="anchorId">As for <see cref="ReplaceAsync"/>.</param>
    /// <param name="keepsSuspensions">
    /// Whether the pump suspensions stay as they are, as in a cleanup of many statuses, which must not change the basal
    /// totals of the time it cleans up. Otherwise they are worked out again from the statuses left.
    /// </param>
    /// <returns>Total number of v4 records deleted; 0 when nothing is stored under the id.</returns>
    Task<int> DeleteStoredAsync(
        string storedId, WriteOrigin origin, CancellationToken ct = default, Guid? anchorId = null, bool keepsSuspensions = false);

    /// <summary>
    /// The deleted override spans an erasure of a device status takes with it: of the spans stored under the key of
    /// its deleted <paramref name="snapshots"/>, those that hold only what the status sent.
    /// </summary>
    Task<IReadOnlyList<StoredTombstone>> GetErasableOverridesAsync(
        IReadOnlyCollection<StoredTombstone> snapshots, CancellationToken ct = default);
}
