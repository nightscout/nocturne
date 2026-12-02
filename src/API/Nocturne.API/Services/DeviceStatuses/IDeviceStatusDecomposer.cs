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
    /// <returns>The decomposition, or <see langword="null"/> when nothing is stored under
    /// <paramref name="storedId"/>.</returns>
    Task<DecompositionResult?> ReplaceAsync(
        string storedId, DeviceStatus deviceStatus, WriteOrigin origin, CancellationToken ct = default);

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
    /// The snapshots, extras and sensor state reports <paramref name="statuses"/> decompose into when none
    /// of them is stored yet, built and attributed to devices as <see cref="DecomposeBatchAsync"/> builds
    /// them, each status under a fresh correlation id. Nothing is written but the devices' seen windows:
    /// the caller inserts the rows, then folds their pump modes (<see cref="FoldInsertedPumpModesAsync"/>).
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A status carries an override or was sent with <c>isValid: false</c>, which settle against stored rows.
    /// </exception>
    Task<UnstoredStatuses> MapUnstoredAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, CancellationToken ct = default);

    /// <summary>
    /// Folds pump snapshots the caller inserted itself into the pump-mode and suspension spans, as
    /// <see cref="DecomposeBatchAsync"/> folds those it stores: each against the newest stored snapshot
    /// dated before it. Folding in time order, as a stream of uploads arrives, gives the spans the uploads
    /// would have.
    /// </summary>
    Task FoldInsertedPumpModesAsync(IReadOnlyList<PumpSnapshot> inserted, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.PumpSuspensionWindowStartAsync"/>
    Task<DateTime> PumpSuspensionWindowStartAsync(DateTime from, DateTime through, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.GetPumpSuspensionInputsAsync"/>
    Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.ReplayPumpModesAsync"/>
    Task<IReadOnlyDictionary<string, DateTime>> ReplayPumpModesAsync(
        IReadOnlyCollection<Guid> snapshotIds, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.GetPumpModeTransitionsAsync"/>
    Task<IReadOnlySet<Guid>> GetPumpModeTransitionsAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.FindFirstMisdatedCareLinkClockAsync"/>
    Task<(DateTime At, TimeSpan Offset)?> FindFirstMisdatedCareLinkClockAsync(CancellationToken ct = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.DeviceStatuses.IDeviceStatusService.CorrectCareLinkClocksAsync"/>
    Task<(Guid? LastId, int Written)> CorrectCareLinkClocksAsync(Guid afterId, int count, CancellationToken ct = default);

    /// <summary>
    /// Deletes every v4 record of the stored device status <paramref name="storedId"/> resolves to:
    /// its snapshots, extras and the override stored under its key.
    /// </summary>
    /// <param name="storedId">The id the stored status projects under: its legacy id, or its anchoring
    /// snapshot's uuid when it has none.</param>
    /// <param name="origin">Write classification, as for <see cref="DecomposeBatchAsync"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Total number of v4 records deleted; 0 when nothing is stored under the id.</returns>
    Task<int> DeleteStoredAsync(string storedId, WriteOrigin origin, CancellationToken ct = default);
}

/// <summary>The rows of <see cref="IDeviceStatusDecomposer.MapUnstoredAsync"/>, by table.</summary>
internal sealed class UnstoredStatuses
{
    public List<ApsSnapshot> Aps { get; } = [];

    public List<PumpSnapshot> Pumps { get; } = [];

    public List<UploaderSnapshot> Uploaders { get; } = [];

    public List<DeviceStatusExtras> Extras { get; } = [];

    public List<SensorStateReport> SensorStates { get; } = [];
}
