using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Tells v1 and v3 clients what a write that names stored rows, not one treatment, changed of the
/// treatments reads serve: a time range, a v4 edit, delete or restore, the recent part of a whole source. A row need not
/// be a treatment of its own. It can be a copy another source's record is served in place of, half of a meal, or a
/// treatment's Note, so what clients hold is read before the write and again after it, and the difference is sent. What
/// writes that overlap sent meanwhile is kept in <see cref="HeldDocuments"/>.
/// </summary>
/// <remarks>
/// <para>
/// A write that names treatments is told from the records it published (<see cref="HiddenTreatmentCopies"/>). That
/// does not do here: a restore publishes no deleted record, a time range can take more rows than are published, and an
/// edit can move a record to another meal, which is not published at all.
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
/// <param name="telling">Told that this tells of the write; none in tests where no one else would.</param>
internal sealed class ServedRowChanges(
    IV4ToLegacyProjectionService projection, IDataEventSink<Treatment> events, IServiceProvider services,
    ILogger<ServedRowChanges> logger, OverlappingWrites? overlapping = null, TreatmentTelling? telling = null)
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
    /// with what that one sends (<see cref="HeldDocuments"/>).
    /// </summary>
    private static readonly TimeSpan TurnWithin = TimeSpan.FromSeconds(10);

    /// <summary>The audit actor of the reads made for a history-clamped caller.</summary>
    private const string Actor = "treatment-row-changes";

    /// <summary>A stored double can be NaN or infinite, which the default options refuse to write.</summary>
    private static readonly JsonSerializerOptions AnyNumber =
        new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>
    /// Runs <paramref name="write"/>, a live edit, delete or restore of <paramref name="rows"/>, and sends what it changed,
    /// whatever ended it: it can fail after its commit. The rows are looked up once the write has its turn, since a
    /// time range deletes what is in it by then. When what clients hold cannot be read, before or after, nothing is sent
    /// and the write stands: a guess could take a dose that a copy still serves from a client.
    /// </summary>
    /// <param name="rows">The rows the write names.</param>
    /// <param name="write">The write.</param>
    /// <param name="ct">Cancels the first read and the write.</param>
    /// <param name="joins">The correlation id the write moves the rows to, if any.</param>
    public Task<T> AnnounceAsync<T>(
        Func<Task<IReadOnlyCollection<StoredTreatmentRow>>> rows, Func<Task<T>> write, CancellationToken ct, Guid? joins = null) =>
        AnnounceAsync(rows, write, joins, foodsChanged: null, ct);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Treatments.ITreatmentService.AnnouncingFoodsAsync{T}"/>
    /// <param name="carbIntakeIds">The carbs.</param>
    /// <param name="write">The write.</param>
    /// <param name="upstream">Sends the treatments; none in tests that send none.</param>
    /// <param name="ct">Cancels the first read and the write.</param>
    public async Task<T> AnnounceFoodsAsync<T>(
        Func<Task<IReadOnlyCollection<Guid>>> carbIntakeIds, Func<Task<T>> write, V4TreatmentChanges? upstream, CancellationToken ct)
    {
        IReadOnlyCollection<Guid> changed = [];
        try
        {
            return await AnnounceAsync(
                async () => [.. (await carbIntakeIds()).Select(id => new StoredTreatmentRow(typeof(CarbIntake), id))],
                write, joins: null, carbs => changed = carbs, ct);
        }
        finally
        {
            // The write can fail after its commit.
            if (upstream is not null)
                await upstream.SendFoodsAsync(changed);
        }
    }

    /// <remarks><paramref name="foodsChanged"/> is told of the carbs whose treatments are served with another food than before the write.</remarks>
    private async Task<T> AnnounceAsync<T>(
        Func<Task<IReadOnlyCollection<StoredTreatmentRow>>> rows, Func<Task<T>> write, Guid? joins,
        Action<IReadOnlyCollection<Guid>>? foodsChanged, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd(services.GetService<ITenantAccessor>()?.TenantId ?? Guid.Empty, _ => new SemaphoreSlim(1, 1));
        var entered = await gate.WaitAsync(TurnWithin, ct);
        try
        {
            return await AnnounceInTurnAsync(rows, write, joins, foodsChanged, ct);
        }
        finally
        {
            if (entered)
                gate.Release();
        }
    }

    private async Task<T> AnnounceInTurnAsync<T>(
        Func<Task<IReadOnlyCollection<StoredTreatmentRow>>> rows, Func<Task<T>> write, Guid? joins,
        Action<IReadOnlyCollection<Guid>>? foodsChanged, CancellationToken ct)
    {
        using var told = telling?.ByTheWriter();
        var held = overlapping?.Held ?? new HeldDocuments();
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
                        served.Add(await projection.GetServedAroundAsync(chunk, joins, ct));
                        held.Read(served[^1].Treatments, served[^1].Around.Select(row => row.Id));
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
                    await SendChangesAsync(held, before, began, foodsChanged);
            }
        }
        finally
        {
            held.Leave();
        }
    }

    private async Task SendChangesAsync(
        HeldDocuments held, IReadOnlyList<ServedRows> before, long? began, Action<IReadOnlyCollection<Guid>>? foodsChanged)
    {
        var entered = await held.Telling.WaitAsync(TurnWithin);
        try
        {
            await SendChangesInTurnAsync(held, before, began, foodsChanged);
        }
        finally
        {
            if (entered)
                held.Telling.Release();
        }
    }

    private async Task SendChangesInTurnAsync(
        HeldDocuments clients, IReadOnlyList<ServedRows> before, long? began, Action<IReadOnlyCollection<Guid>>? foodsChanged)
    {
        var now = await TryReadAsync<List<ServedRows>?>(
            async projection =>
            {
                List<ServedRows> served = [];
                foreach (var around in before)
                    served.Add(await projection.GetServedNowAsync(around, CancellationToken.None));
                return served;
            },
            null);
        if (now is null)
            return;

        foodsChanged?.Invoke(CarbsOfAnotherFood(before, now));
        var held = clients.Of(
            before.Concat(now).SelectMany(read => read.Treatments), before.Concat(now).SelectMany(read => read.Around).Select(row => row.Id));
        var after = ById(now.SelectMany(n => n.Treatments));
        List<Treatment> created = [.. after.Values.Where(t => !held.ContainsKey(t.Id!))];
        List<Treatment> updated = [.. after.Values.Where(t => held.TryGetValue(t.Id!, out var was) && !IsSame(was, t))];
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
                rows => ReadAsync(projection => projection.GetServedRowsAsync(rows, CancellationToken.None)),
                logger: logger, withheld: WithheldAsync)
            .TellAsync(told, [.. before.SelectMany(b => b.Written).Select(row => row.Id)], began);
    }

    /// <summary>
    /// Sends what <paramref name="change"/>, a committed write, changed of the treatments reads serve.
    /// </summary>
    /// <remarks>
    /// Nothing was read before the write, whose rows are known only from it. A treatment is new to clients when the row
    /// that leads it was inserted and joined no stored duplicate group (<see cref="ServedCopies"/>); what the write took
    /// from other treatments is read apart (<see cref="ServedReshape"/>).
    /// </remarks>
    /// <param name="change">The write.</param>
    /// <param name="began"><see cref="OverlappingWrites.Begin"/> of the write; the start of the scope when it has none.</param>
    internal async Task TellOfAsync(RecordTypeChange change, long? began)
    {
        var copies = HiddenTreatmentCopies.Of(change);
        var inserted = copies.Inserted[change.RecordType].ToHashSet();
        var updated = change.Updated.Select(HiddenTreatmentCopies.RowOf).OfType<Guid>().ToHashSet();
        var separated = change.Separated.Select(HiddenTreatmentCopies.RowOf).OfType<Guid>().ToHashSet();
        Guid[] written = [.. inserted.Union(updated).Union(separated).Except(copies.Deleted[change.RecordType])];
        var told = await ReadAsync(projection => WrittenAsync(projection, change, written, copies, inserted, updated, separated));
        await new ServedTreatmentEvents(
                events, overlapping,
                rows => ReadAsync(projection => projection.GetServedRowsAsync(rows, CancellationToken.None)),
                (write, besideStored) => ReadAsync(projection => projection.GetReshapedAsync(write, besideStored, CancellationToken.None)),
                logger, WithheldAsync)
            .TellWriteAsync(told, MovedSpans(change), copies, began, inserted, written);
    }

    /// <summary>
    /// The treatments of the spans the write moved to another category, which clients drop unless reads serve them in the
    /// new one under the same id.
    /// </summary>
    private static List<Treatment> MovedSpans(RecordTypeChange change) =>
    [
        .. change.Vacated.OfType<StateSpan>().Where(span => span.RecordId is not null)
            .Select(span => new Treatment { Id = span.RecordId.ToString(), RecordId = span.RecordId, Mills = span.StartMills, IsValid = false }),
    ];

    private static async Task<ToldChanges> WrittenAsync(
        IV4ToLegacyProjectionService projection, RecordTypeChange change, IReadOnlyCollection<Guid> written, LinkedCopies copies,
        IReadOnlySet<Guid> inserted, IReadOnlySet<Guid> updated, IReadOnlySet<Guid> separated)
    {
        if (written.Count == 0)
            return ToldChanges.None;

        var model = change.RecordType;
        var noted = change.Created.Concat(change.Updated).OfType<Note>().Select(note => LegacyIdCase.Stored(note.LegacyId)).OfType<string>().ToHashSet();
        var now = await projection.GetServedRecordsAsync(
            [.. written.Select(id => new StoredTreatmentRow(model, id))], CancellationToken.None);
        var grouped = now.Groups.SelectMany(group => group).Where(written.Contains).ToList();
        var linked = grouped.Count == 0
            ? null
            : await projection.GetServedCopiesAsync(
                new CopyWrite(copies, inserted, updated, grouped.ToLookup(_ => model)), CancellationToken.None);
        var changes = now.Served
            .Where(t => linked?.Records.Contains(t.RecordId ?? Guid.Empty) != true && CarriesAWritten(t))
            .Select(t => new ServedChange(t, Created: t.RecordId is { } lead && inserted.Contains(lead)))
            .Concat(linked?.Changes ?? []);
        return new ToldChanges(
        [
            .. changes.GroupBy(served => served.Served.Id)
                .Select(same => IsSeparated(same.First().Served)
                    ? new ServedChange(same.First().Served, Created: true) { MayBeHeld = true }
                    : new ServedChange(same.First().Served, same.Any(served => served.Created))),
        ])
        {
            Groups = now.Groups,
            Untold = linked?.Untold ?? new HashSet<Guid>(),
            Removed = [.. linked?.Removed ?? [], .. now.Served.Where(IsSeparated).Select(CarbsApart).OfType<Treatment>()],
        };

        bool IsSeparated(Treatment t) => t.RecordId is { } lead && separated.Contains(lead);

        // The carbs of a bolus that reads hid were served apart.
        static Treatment? CarbsApart(Treatment meal) => meal.CarbsRecordId is { } carbs
            ? new Treatment { Id = carbs.ToString(), RecordId = carbs, Mills = meal.Mills, IsValid = false }
            : null;

        bool CarriesAWritten(Treatment t) =>
            t.RecordId is not { } lead
            || written.Contains(lead)
            || (t.CarbsRecordId is { } carbs && written.Contains(carbs))
            || (LegacyIdCase.Stored(t.LegacyId) is { } key && noted.Contains(key))
            || now.DoseParts[lead].Any(written.Contains);
    }

    private Task<IReadOnlySet<Guid>> WithheldAsync(IReadOnlyCollection<Guid> rows) =>
        ReadAsync(projection => projection.GetWithheldFromLoopsAsync(rows, CancellationToken.None));

    private static List<Guid> CarbsOfAnotherFood(IReadOnlyList<ServedRows> before, IReadOnlyList<ServedRows> now)
    {
        var was = ById(before.SelectMany(b => b.Treatments));
        return
        [
            .. ById(now.SelectMany(n => n.Treatments)).Values
                .Where(t => was.TryGetValue(t.Id!, out var old) && (old.FoodType, old.Fat, old.Protein) != (t.FoodType, t.Fat, t.Protein))
                .Select(t => t.CarbsRecordId ?? t.RecordId).OfType<Guid>(),
        ];
    }

    private static Dictionary<string, Treatment> ById(IEnumerable<Treatment> served) =>
        served.Where(t => t.Id is not null).DistinctBy(t => t.Id).ToDictionary(t => t.Id!, StringComparer.Ordinal);

    /// <remarks>
    /// Equal content can come from other records, whose own documents clients then hold no more. The write that takes
    /// those away says where they are now (<see cref="ServedTreatmentEvents"/>), so it sends the treatment.
    /// </remarks>
    private static bool IsSame(Treatment held, Treatment served) =>
        held.CarbsRecordId == served.CarbsRecordId && held.DosePartIds.SequenceEqual(served.DosePartIds) && Json(held) == Json(served);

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

    /// <summary>
    /// What v1 and v3 clients of the tenant are served, read as no one when the caller's history clamp would hide a part.
    /// </summary>
    internal async Task<T> ReadAsync<T>(Func<IV4ToLegacyProjectionService, Task<T>> read)
    {
        if (services.GetService<ICategoryReadContext>() is not { IsHistoryClamped: true })
            return await read(projection);

        await using var job = TenantJobScope.Open(services, services.GetRequiredService<ITenantAccessor>().Context, Actor);
        return await read(job.ServiceProvider.GetRequiredService<IV4ToLegacyProjectionService>());
    }
}
