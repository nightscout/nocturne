using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;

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

    /// <summary>Writes the seed's heart rates and step counts.</summary>
    Task WriteActivityAsync(IReadOnlyList<HeartRate> heartRates, IReadOnlyList<StepCount> steps, CancellationToken ct);
}

/// <summary>
/// Writes seeded history in chunks of up to <see cref="ChunkSize"/> records a table, where an upload is a
/// batch of hundreds, inside an <see cref="ArrayInsertScope"/>: each table's new rows are inserted with one statement
/// a chunk of rows rather than one a row. Readings and device statuses are inserted with one bulk create a table
/// (<see cref="IEntryService.ImportSeededEntriesAsync"/>, <see cref="IDeviceStatusService.ImportSeededDeviceStatusesAsync"/>),
/// which runs each table's own derivations: stream flags in its transaction, duplicate links and the change
/// report after it. Treatments are imported through <see cref="ITreatmentService.ImportTreatmentsAsync"/>. The
/// pump-mode spans are folded once every chunk is in, oldest first, by the replay a refold runs
/// (<see cref="IDeviceStatusService.ReplayPumpModesAsync"/>), so a chunk written ahead of older ones folds as the
/// stream of uploads would have.
/// </summary>
/// <remarks>
/// A record whose legacy id a stored row carries is skipped by the bulk create, so a range written again
/// keeps its rows. Only the device statuses whose snapshots were inserted write their extras. The seed runs in a
/// system-attributed scope (<see cref="SampleDataSeeder.SeedInTenantScopeAsync"/>), which the array insert requires.
/// </remarks>
internal sealed class SampleDataHistoryWriter(
    IEntryService entries,
    IDeviceStatusService statuses,
    ITreatmentService treatments,
    IHeartRateService heartRateService,
    IStepCountService stepCounts) : ISampleDataHistoryWriter
{
    internal const int ChunkSize = 5_000;

    /// <summary>The heart rates or step counts a create writes, each create broadcasting every row it stored to the tenant's viewers.</summary>
    internal const int ActivityChunkSize = 500;

    private readonly List<(DateTime At, Guid Id)> _insertedPumps = [];

    public async Task WriteAsync(SampleDataChunk chunk, string dataSource, CancellationToken ct)
    {
        using var arrays = ArrayInsertScope.Open();
        foreach (var batch in chunk.Entries.Chunk(ChunkSize))
            await entries.ImportSeededEntriesAsync(batch, ct);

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
            _insertedPumps.AddRange(await statuses.ImportSeededDeviceStatusesAsync(batch, dataSource, ct));
    }

    public async Task CompleteAsync(CancellationToken ct)
    {
        foreach (var batch in _insertedPumps.OrderBy(p => p.At).Chunk(ChunkSize))
            await statuses.ReplayPumpModesAsync([.. batch.Select(p => p.Id)], WriteOrigin.Backfill, cancellationToken: ct);
        _insertedPumps.Clear();
    }

    public async Task WriteActivityAsync(
        IReadOnlyList<HeartRate> heartRates, IReadOnlyList<StepCount> steps, CancellationToken ct)
    {
        using var arrays = ArrayInsertScope.Open();
        foreach (var batch in heartRates.Chunk(ActivityChunkSize))
            await heartRateService.CreateHeartRatesAsync(batch, WriteOrigin.Backfill, ct);
        foreach (var batch in steps.Chunk(ActivityChunkSize))
            await stepCounts.CreateStepCountsAsync(batch, WriteOrigin.Backfill, ct);
    }
}
