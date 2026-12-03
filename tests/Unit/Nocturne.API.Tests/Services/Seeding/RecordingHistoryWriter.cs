using Nocturne.API.Services.Seeding;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// Keeps every chunk a seed writes, in order. Treatments are passed on to <paramref name="treatments"/>, when given,
/// since the steps after the history read what their decomposition stored.
/// </summary>
internal sealed class RecordingHistoryWriter(ITreatmentService? treatments = null) : ISampleDataHistoryWriter
{
    public List<SampleDataChunk> Chunks { get; } = [];

    public int Completions { get; private set; }

    /// <summary>Runs before each chunk is kept, with the chunk's index.</summary>
    public Func<int, CancellationToken, Task>? BeforeChunk { get; set; }

    public async Task WriteAsync(SampleDataChunk chunk, string dataSource, CancellationToken ct)
    {
        if (Completions > 0)
            throw new InvalidOperationException("A chunk was written after the history was completed.");
        if (BeforeChunk is { } before)
            await before(Chunks.Count, ct);
        Chunks.Add(chunk);
        if (treatments is not null && chunk.Treatments.Count > 0)
            await treatments.ImportTreatmentsAsync(chunk.Treatments, ct);
    }

    public Task CompleteAsync(CancellationToken ct)
    {
        Completions++;
        return Task.CompletedTask;
    }

    public List<HeartRate> HeartRates { get; } = [];

    public List<StepCount> Steps { get; } = [];

    public Task WriteActivityAsync(IReadOnlyList<HeartRate> heartRates, IReadOnlyList<StepCount> steps, CancellationToken ct)
    {
        HeartRates.AddRange(heartRates);
        Steps.AddRange(steps);
        return Task.CompletedTask;
    }
}
