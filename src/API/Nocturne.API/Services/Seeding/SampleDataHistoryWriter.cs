using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Seeding;

/// <summary>The generated records of a run of timeline steps, written together.</summary>
internal sealed class SampleDataChunk
{
    public List<Entry> Entries { get; } = [];

    public List<Treatment> Treatments { get; } = [];

    public List<DeviceStatus> Statuses { get; } = [];

    public bool IsEmpty => Entries.Count == 0 && Treatments.Count == 0 && Statuses.Count == 0;

    public void Add(SampleDataSeeder.StepRecords records)
    {
        Entries.AddRange(records.Entries);
        Treatments.AddRange(records.Treatments);
        if (records.Status is { } status)
            Statuses.Add(status);
    }
}

/// <summary>Writes a seed's generated history; see <see cref="SampleDataHistoryWriter"/>.</summary>
internal interface ISampleDataHistoryWriter
{
    /// <summary>Writes <paramref name="chunk"/>, stamped with <paramref name="dataSource"/>.</summary>
    Task WriteAsync(SampleDataChunk chunk, string dataSource, CancellationToken ct);

    /// <summary>Folds the pump modes of every chunk written, oldest first. Called once, after the last chunk.</summary>
    Task CompleteAsync(CancellationToken ct);
}

/// <summary>
/// Writes seeded history in chunks of up to <see cref="ChunkSize"/> records a table, where an upload is a
/// batch of hundreds. Readings and device statuses are mapped by their decomposers
/// (<see cref="IEntryDecomposer.MapUnstoredAsync"/>, <see cref="IDeviceStatusDecomposer.MapUnstoredAsync"/>)
/// and inserted with one bulk create per table, which runs each table's own derivations: stream flags in
/// its transaction, duplicate links and the change report after it. Treatments are imported through
/// <see cref="ITreatmentService"/>. The pump-mode spans are folded once every chunk is in, oldest first, by the
/// replay a refold runs (<see cref="IDeviceStatusDecomposer.ReplayPumpModesAsync"/>), so a chunk written ahead of
/// older ones folds as the stream of uploads would have.
/// </summary>
/// <remarks>
/// A record whose legacy id a stored row carries is skipped by the bulk create, so a range written again
/// keeps its rows. Only the device statuses whose snapshots were inserted write their extras.
/// </remarks>
internal sealed class SampleDataHistoryWriter(
    IEntryDecomposer entries,
    IDeviceStatusDecomposer statuses,
    ITreatmentService treatments,
    ISensorGlucoseRepository sensorGlucose,
    IMeterGlucoseRepository meterGlucose,
    ICalibrationRepository calibrations,
    IApsSnapshotRepository apsSnapshots,
    IPumpSnapshotRepository pumpSnapshots,
    IUploaderSnapshotRepository uploaderSnapshots,
    IDeviceStatusExtrasRepository extras,
    ISensorStateReportRepository sensorStates,
    ILoopClosedLoopStamper closedLoop) : ISampleDataHistoryWriter
{
    internal const int ChunkSize = 5_000;

    private readonly List<(DateTime At, Guid Id)> _insertedPumps = [];

    public async Task WriteAsync(SampleDataChunk chunk, string dataSource, CancellationToken ct)
    {
        foreach (var batch in chunk.Entries.Chunk(ChunkSize))
            await WriteEntriesAsync(batch, ct);

        foreach (var batch in chunk.Treatments.Chunk(ChunkSize))
        {
            var decomposed = await treatments.ImportTreatmentsAsync(batch, ct);
            // Every shape the demo generator emits is one Nocturne stores, so a skip is a
            // generator/decomposer mismatch that would leave the tenant without that history.
            if (decomposed.SkippedUnsupported > 0)
            {
                throw new InvalidOperationException(
                    $"Sample-data seeding skipped {decomposed.SkippedUnsupported} generated "
                    + "treatments whose event type the decomposer does not store.");
            }
        }

        foreach (var batch in chunk.Statuses.Chunk(ChunkSize))
            await WriteStatusesAsync(batch, dataSource, ct);
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        foreach (var batch in _insertedPumps.OrderBy(p => p.At).Chunk(ChunkSize))
            await statuses.ReplayPumpModesAsync([.. batch.Select(p => p.Id)], ct);
        _insertedPumps.Clear();
    }

    private async Task WriteEntriesAsync(IReadOnlyList<Entry> batch, CancellationToken ct)
    {
        var mapped = await entries.MapUnstoredAsync(batch, ct);
        if (mapped.Unsupported > 0)
        {
            throw new InvalidOperationException(
                $"Sample-data seeding generated {mapped.Unsupported} entries of a type Nocturne does not store.");
        }

        await sensorGlucose.BulkCreateAsync(mapped.SensorGlucose, WriteOrigin.Backfill, ct);
        await meterGlucose.BulkCreateAsync(mapped.MeterGlucose, WriteOrigin.Backfill, ct);
        await calibrations.BulkCreateAsync(mapped.Calibrations, WriteOrigin.Backfill, ct);
    }

    private async Task WriteStatusesAsync(IReadOnlyList<DeviceStatus> batch, string dataSource, CancellationToken ct)
    {
        var mapped = await statuses.MapUnstoredAsync(batch, dataSource, ct);

        var aps = (await apsSnapshots.BulkCreateAsync(mapped.Aps, WriteOrigin.Backfill, ct)).ToList();
        var pumps = (await pumpSnapshots.BulkCreateAsync(mapped.Pumps, WriteOrigin.Backfill, ct)).ToList();
        var uploaders = (await uploaderSnapshots.BulkCreateAsync(mapped.Uploaders, WriteOrigin.Backfill, ct)).ToList();
        _insertedPumps.AddRange(pumps.Select(p => (p.Timestamp, p.Id)));
        await closedLoop.AfterSnapshotsWrittenAsync(aps, ct);

        var groups = aps.Select(a => a.CorrelationId)
            .Concat(pumps.Select(p => p.CorrelationId))
            .Concat(uploaders.Select(u => u.CorrelationId))
            .OfType<Guid>()
            .ToHashSet();
        await extras.BulkCreateAsync(
            [.. mapped.Extras.Where(e => groups.Contains(e.CorrelationId))], WriteOrigin.Backfill, ct);
        await sensorStates.BulkCreateAsync(
            [.. mapped.SensorStates.Where(s => s.CorrelationId is { } id && groups.Contains(id))], WriteOrigin.Backfill, ct);
    }
}
