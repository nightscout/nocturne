using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Tells v1 and v3 clients what a delete that names stored rows, not one treatment, changed of the treatments reads
/// serve: a pull, a time range, a v4 delete. A row need not be a treatment of its own. It can be a copy another
/// source's record is served in place of, half of a meal, or a treatment's Note, so what clients hold is read before
/// the delete and again after it, and the difference is sent.
/// </summary>
/// <remarks>
/// Write-back is told nothing of a treatment that takes a deleted one's place, since no one wrote it
/// (<see cref="IDataEventSink{T}.OnServedChangedAsync"/>).
/// </remarks>
internal sealed class ServedTreatmentDeletes(
    IV4ToLegacyProjectionService projection, IDataEventSink<Treatment> events, ILogger<ServedTreatmentDeletes> logger)
{
    /// <summary>Rows whose treatments are read together.</summary>
    internal const int RowsPerRead = 1_000;

    /// <summary>A stored double can be NaN or infinite, which the default options refuse to write.</summary>
    private static readonly JsonSerializerOptions AnyNumber =
        new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>
    /// Runs <paramref name="delete"/>, a live delete of <paramref name="rows"/>, and sends what it changed, whatever
    /// ended it: a delete can fail after its commit. Rows of a type no treatment is served from are left out. When what
    /// clients hold cannot be read, before or after, nothing is sent and the delete stands: a guess could take a dose
    /// that a copy still serves from a client.
    /// </summary>
    public async Task<T> AnnounceAsync<T>(
        IEnumerable<StoredTreatmentRow> rows, Func<Task<T>> delete, CancellationToken ct)
    {
        var before = await ReadAsync(
            async () =>
            {
                List<ServedRows> served = [];
                foreach (var chunk in rows.Where(r => LegacyTreatmentTables.Models.Contains(r.Model)).Distinct().Chunk(RowsPerRead))
                    served.Add(await projection.GetServedAroundAsync(chunk, ct));
                return served;
            },
            []);
        try
        {
            return await delete();
        }
        finally
        {
            if (before.Count > 0)
                await SendChangesAsync(before);
        }
    }

    private async Task SendChangesAsync(IReadOnlyList<ServedRows> before)
    {
        var after = await ReadAsync(
            async () =>
            {
                List<Treatment> served = [];
                foreach (var around in before)
                    served.AddRange(await projection.GetServedFromAsync(around.Rows, CancellationToken.None));
                return ById(served);
            },
            null);
        if (after is null)
            return;

        var held = ById(before.SelectMany(b => b.Treatments));
        foreach (var gone in held.Values.Where(t => !after.ContainsKey(t.Id!)))
            await events.OnDeletedAsync(gone, CancellationToken.None);

        List<Treatment> created = [.. after.Values.Where(t => !held.ContainsKey(t.Id!))];
        List<Treatment> updated = [.. after.Values.Where(t => held.TryGetValue(t.Id!, out var was) && Json(was) != Json(t))];
        if (created.Count + updated.Count > 0)
            await events.OnServedChangedAsync(created, updated, CancellationToken.None);
    }

    private static Dictionary<string, Treatment> ById(IEnumerable<Treatment> served) =>
        served.Where(t => t.Id is not null).DistinctBy(t => t.Id).ToDictionary(t => t.Id!, StringComparer.Ordinal);

    private static string Json(Treatment treatment) => JsonSerializer.Serialize(treatment, AnyNumber);

    private async Task<T> ReadAsync<T>(Func<Task<T>> read, T failed)
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The treatments a delete changes could not be read, so clients are not told of it");
            return failed;
        }
    }
}
