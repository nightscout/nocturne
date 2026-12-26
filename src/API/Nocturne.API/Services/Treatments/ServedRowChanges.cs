using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Tells v1 and v3 clients what a delete or restore that names stored rows, not one treatment, changed of the
/// treatments reads serve: a time range, a v4 delete or restore. A row need not be a treatment of its own. It
/// can be a copy another source's record is served in place of, half of a meal, or a treatment's Note, so what clients
/// hold is read before the write and again after it, and the difference is sent. What writes that overlap sent meanwhile
/// is kept in <see cref="HeldTreatments"/>.
/// </summary>
/// <remarks>
/// <para>
/// A write that names treatments is told from the records it published (<see cref="HiddenTreatmentCopies"/>). That
/// does not do here: a restore publishes no deleted record, and a time range can take more rows than are published.
/// </para>
/// <para>
/// Write-back is told nothing of a treatment that takes a deleted one's place, since no one wrote it
/// (<see cref="IDataEventSink{T}.OnServedChangedAsync"/>).
/// </para>
/// <para>
/// The events go to every client of the tenant, so a history-clamped caller's reads are made as no one
/// (<see cref="TenantJobScope"/>): a copy its clamp hides can be what is served now. Nothing read is answered.
/// </para>
/// </remarks>
/// <param name="projection">The reads of a caller that is not clamped.</param>
/// <param name="events">The sends.</param>
/// <param name="services">The caller's services.</param>
/// <param name="logger">Told of a failed read.</param>
/// <param name="overlapping">The writes that overlap this scope's; none in tests of one write.</param>
internal sealed class ServedRowChanges(
    IV4ToLegacyProjectionService projection, IDataEventSink<Treatment> events, IServiceProvider services,
    ILogger<ServedRowChanges> logger, OverlappingWrites? overlapping = null)
{
    /// <summary>Rows whose treatments are read together.</summary>
    internal const int RowsPerRead = 1_000;

    /// <summary>
    /// Held by a tenant's write from the first read to the send. The halves of a meal deleted in two requests at once
    /// would each compare with a read the other is missing from, and neither would tell of the carbs left between them.
    /// In-process, so two API processes can still cross.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>
    /// How long a write waits for the one before it, which can be waiting for an upstream. It then goes on, and compares
    /// with what that one sends (<see cref="HeldTreatments"/>).
    /// </summary>
    private static readonly TimeSpan TurnWithin = TimeSpan.FromSeconds(10);

    /// <summary>The audit actor of the reads made for a history-clamped caller.</summary>
    private const string Actor = "treatment-row-changes";

    /// <summary>A stored double can be NaN or infinite, which the default options refuse to write.</summary>
    private static readonly JsonSerializerOptions AnyNumber =
        new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>
    /// Runs <paramref name="write"/>, a live delete or restore of <paramref name="rows"/>, and sends what it changed,
    /// whatever ended it: it can fail after its commit. The rows are looked up once the write has its turn, since a
    /// time range deletes what is in it by then. When what clients hold cannot be read, before or after, nothing is sent
    /// and the write stands: a guess could take a dose that a copy still serves from a client.
    /// </summary>
    public async Task<T> AnnounceAsync<T>(
        Func<Task<IReadOnlyCollection<StoredTreatmentRow>>> rows, Func<Task<T>> write, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd(services.GetService<ITenantAccessor>()?.TenantId ?? Guid.Empty, _ => new SemaphoreSlim(1, 1));
        var entered = await gate.WaitAsync(TurnWithin, ct);
        try
        {
            return await AnnounceInTurnAsync(rows, write, ct);
        }
        finally
        {
            if (entered)
                gate.Release();
        }
    }

    private async Task<T> AnnounceInTurnAsync<T>(
        Func<Task<IReadOnlyCollection<StoredTreatmentRow>>> rows, Func<Task<T>> write, CancellationToken ct)
    {
        var held = overlapping?.Held ?? new HeldTreatments();
        held.Enter();
        try
        {
            var began = overlapping?.Begin();
            var before = await TryReadAsync(
                async projection =>
                {
                    List<ServedRows> served = [];
                    foreach (var chunk in (await rows()).Distinct().Chunk(RowsPerRead))
                    {
                        served.Add(await projection.GetServedAroundAsync(chunk, ct));
                        held.Read(served[^1]);
                    }

                    return served;
                },
                []);
            try
            {
                return await write();
            }
            finally
            {
                if (before.Count > 0)
                    await SendChangesAsync(held, before, began);
            }
        }
        finally
        {
            held.Leave();
        }
    }

    private async Task SendChangesAsync(HeldTreatments held, IReadOnlyList<ServedRows> before, long? began)
    {
        var entered = await held.Telling.WaitAsync(TurnWithin);
        try
        {
            await SendChangesInTurnAsync(held, before, began);
        }
        finally
        {
            if (entered)
                held.Telling.Release();
        }
    }

    private async Task SendChangesInTurnAsync(HeldTreatments clients, IReadOnlyList<ServedRows> before, long? began)
    {
        var now = await TryReadAsync<List<ServedRows>?>(
            async projection =>
            {
                List<ServedRows> served = [];
                foreach (var read in before)
                {
                    var first = await projection.GetServedNowAsync(read, CancellationToken.None);
                    // A treatment another write sent can hold a row of this one beside rows of its own.
                    var others = clients.RowsOf(clients.Of([first]).Values).Except(first.Around).ToList();
                    served.Add(others.Count == 0
                        ? first
                        : await projection.GetServedNowAsync(first with { Around = [.. first.Around, .. others] }, CancellationToken.None));
                }

                return served;
            },
            null);
        if (now is null)
            return;

        var held = clients.Of([.. before, .. now]);
        var after = ById(now.SelectMany(n => n.Treatments));
        List<Treatment> created = [.. after.Values.Where(t => !held.ContainsKey(t.Id!))];
        List<Treatment> updated = [.. after.Values.Where(t => held.TryGetValue(t.Id!, out var was) && Json(was) != Json(t))];
        List<Treatment> removed = [.. held.Values.Where(t => !after.ContainsKey(t.Id!))];
        foreach (var treatment in removed)
            treatment.IsValid = false;
        var told = new ToldChanges(
        [
            .. created.Select(t => new ServedChange(t, Created: true)), .. updated.Select(t => new ServedChange(t, Created: false)),
        ])
        {
            Removed = removed,
        };
        await new ServedTreatmentEvents(
                events, overlapping,
                rows => ReadAsync(projection => projection.GetServedRowsAsync(rows, CancellationToken.None)))
            .TellAsync(told, [.. before.SelectMany(b => b.Written).Select(row => row.Id)], began);
    }

    private static Dictionary<string, Treatment> ById(IEnumerable<Treatment> served) =>
        served.Where(t => t.Id is not null).DistinctBy(t => t.Id).ToDictionary(t => t.Id!, StringComparer.Ordinal);

    private static string Json(Treatment treatment) => JsonSerializer.Serialize(treatment, AnyNumber);

    private async Task<T> TryReadAsync<T>(Func<IV4ToLegacyProjectionService, Task<T>> read, T failed)
    {
        try
        {
            return await ReadAsync(read);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The treatments a write changes could not be read, so clients are not told of it");
            return failed;
        }
    }

    private async Task<T> ReadAsync<T>(Func<IV4ToLegacyProjectionService, Task<T>> read)
    {
        if (services.GetService<ICategoryReadContext>() is not { IsHistoryClamped: true })
            return await read(projection);

        await using var job = TenantJobScope.Open(services, services.GetRequiredService<ITenantAccessor>().Context, Actor);
        return await read(job.ServiceProvider.GetRequiredService<IV4ToLegacyProjectionService>());
    }
}
