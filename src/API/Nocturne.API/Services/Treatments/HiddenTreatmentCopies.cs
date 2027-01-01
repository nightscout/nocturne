using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>What a write did to treatment records that changes which of them reads show.</summary>
/// <param name="Hidden">Those it left as copies reads hide (<see cref="RecordTypeChange.Hidden"/>), by model.</param>
/// <param name="Joined">Those it inserted into a stored duplicate group (<see cref="RecordTypeChange.Joined"/>), by model.</param>
/// <param name="Inserted">Those it inserted, by model.</param>
/// <param name="Deleted">Those it deleted, by model.</param>
/// <param name="Resized">
/// The boluses and carb intakes of a correlation as they were before it changed their amount, which decides the two that
/// are served as its Meal Bolus (<see cref="LegacyTreatmentTables.MealHalf{T}"/>).
/// </param>
/// <param name="DeletedCopies">Those of <paramref name="Deleted"/> reads already hid (<see cref="RecordTypeChange.DeletedCopies"/>).</param>
internal sealed record LinkedCopies(
    ILookup<Type, Guid> Hidden, ILookup<Type, Guid> Joined, ILookup<Type, Guid> Inserted, ILookup<Type, Guid> Deleted,
    IReadOnlySet<Guid> DeletedCopies, IReadOnlyList<IV4Record> Resized)
{
    /// <summary>Those of <see cref="Hidden"/> it took the place of (<see cref="RecordTypeChange.Outranked"/>), and any it inserted as a copy.</summary>
    public IReadOnlySet<Guid> Outranked { get; init; } = new HashSet<Guid>();

    /// <summary>The boluses, extended parts and carbs it inserted, or whose dose or time it changed.</summary>
    public IReadOnlySet<Guid> Dosed { get; init; } = new HashSet<Guid>();

    /// <summary>The records it deleted that v1 and v3 serve as treatments, or in one.</summary>
    public IReadOnlyList<V4TreatmentChanges.Row> DeletedRows { get; init; } = [];

    /// <summary>
    /// The state spans it changed of a category that v1 and v3 serve as treatments, those another span ended or released
    /// included, each once.
    /// </summary>
    public IReadOnlyList<V4TreatmentChanges.Row> ChangedSpans { get; init; } = [];

    /// <summary>The activities a connector wrote, by the id v1 serves each under (<see cref="V4TreatmentChanges.ActivityKeyOf"/>).</summary>
    public IReadOnlyCollection<string> Activities { get; init; } = [];

    /// <summary>The rows of the time spans a connector deleted that v1 serves as activities.</summary>
    public IReadOnlyCollection<RowOfDelete> DeletedActivities { get; init; } = [];

    /// <summary>The records it moved to another correlation id, each once, from the first it left (<see cref="RecordTypeChange.Regrouped"/>).</summary>
    public IReadOnlyList<RegroupedRecord> Regrouped { get; init; } = [];

    public static LinkedCopies None { get; } = new HiddenTreatmentCopies().Take();
}

/// <summary>
/// Keeps the treatment records the live writes of its scope linked as copies, inserted, deleted or gave another dose or
/// time, for <see cref="TreatmentService"/> to announce the write by.
/// </summary>
internal sealed class HiddenTreatmentCopies : IRecordChangeSubscriber
{
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _hidden = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _joined = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _inserted = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _deleted = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _deletedCopies = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _outranked = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _dosed = new();
    private readonly ConcurrentQueue<IV4Record> _resized = new();

    private readonly ConcurrentQueue<V4TreatmentChanges.Row> _deletedRows = new();
    private readonly ConcurrentQueue<V4TreatmentChanges.Row> _changedSpans = new();
    private readonly ConcurrentQueue<RegroupedRecord> _regrouped = new();
    private readonly ConcurrentDictionary<string, byte> _activities = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<RowOfDelete, byte> _deletedActivities = new();

    /// <summary>
    /// Whether the activities written are kept, which they are only during the write of a connector: nothing else takes
    /// them, and an import can write very many.
    /// </summary>
    public bool KeepsActivities { get; set; }

    public RecordChangeStage Stage => RecordChangeStage.Invalidate;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            // Upstream gets what a connector's first sync deletes and changes too, which no client is told of.
            if (LegacyTreatmentTables.Models.Contains(change.RecordType))
            {
                foreach (var row in change.Deleted.Select(V4TreatmentChanges.DeletedRowOf).OfType<V4TreatmentChanges.Row>())
                    _deletedRows.Enqueue(row);
            }

            if (change.RecordType == typeof(StateSpan))
            {
                foreach (var row in change.Updated.Select(V4TreatmentChanges.RowOf).OfType<V4TreatmentChanges.Row>())
                    _changedSpans.Enqueue(row);
            }

            if (KeepsActivities)
            {
                foreach (var id in change.Created.Concat(change.Updated).Select(V4TreatmentChanges.ActivityKeyOf).OfType<string>())
                    _activities[id] = 0;
                foreach (var span in change.Deleted.OfType<StateSpan>().Where(V4TreatmentChanges.IsActivity))
                {
                    if (span.RecordId is { } id)
                        _deletedActivities[new RowOfDelete(id, span.OriginalId ?? id.ToString())] = 0;
                }
            }

            if (change.Origin == WriteOrigin.Live)
                Keep(change);
        }

        return Task.CompletedTask;
    }

    /// <summary>Whether <paramref name="record"/> is insulin or carbs a treatment is served from, the extended part of a bolus included.</summary>
    public static bool IsDose(object record) => record is Bolus or CarbIntake or TempBasal { ExtendedBolusRate: not null };

    /// <summary>What <paramref name="change"/> alone did.</summary>
    public static LinkedCopies Of(RecordTypeChange change)
    {
        var copies = new HiddenTreatmentCopies();
        copies.Keep(change);
        return copies.Take();
    }

    private void Keep(RecordTypeChange change)
    {
        foreach (var regrouped in change.Regrouped)
            _regrouped.Enqueue(regrouped);
        if (!LegacyTreatmentTables.Models.Contains(change.RecordType))
            return;

        Keep(_hidden, change.Hidden);
        Keep(_outranked, change.Outranked);
        Keep(_joined, change.Joined);
        Keep(_inserted, change.Created.Select(RowOf).OfType<Guid>());
        Keep(_deleted, change.Deleted.Select(RowOf).OfType<Guid>());
        Keep(_deletedCopies, change.DeletedCopies);
        Keep(_dosed, DosedBy(change));
        var updated = change.Updated.OfType<IV4Record>().ToLookup(record => record.Id);
        foreach (var before in change.Vacated.OfType<IV4Record>())
        {
            if (before.CorrelationId is not null && updated[before.Id].Any(after => AmountOf(after) != AmountOf(before)))
                _resized.Enqueue(before);
        }

        void Keep(ConcurrentQueue<(Type Model, Guid Id)> kept, IEnumerable<Guid> ids)
        {
            foreach (var id in ids)
                kept.Enqueue((change.RecordType, id));
        }
    }

    private static IEnumerable<Guid> DosedBy(RecordTypeChange change)
    {
        if (change.RecordType != typeof(Bolus) && change.RecordType != typeof(CarbIntake) && change.RecordType != typeof(TempBasal))
            return [];

        var before = change.Vacated.Cast<IV4Record>().DistinctBy(record => record.Id).ToDictionary(record => record.Id);
        return change.Created.Cast<IV4Record>()
            .Concat(change.Updated.Cast<IV4Record>().Where(record => !before.TryGetValue(record.Id, out var was) || GivesAnother(was, record)))
            .Where(IsDose)
            .Select(record => record.Id);
    }

    /// <remarks>
    /// An edit of a meal restates both halves, and gives carbs with foods the fat and protein the foods add up to, so
    /// those two do not tell that the carbs of a connector were changed.
    /// </remarks>
    private static bool GivesAnother(IV4Record was, IV4Record now) => was.Mills != now.Mills || (was, now) switch
    {
        (Bolus before, Bolus after) => (before.Insulin, before.Duration) != (after.Insulin, after.Duration),
        (CarbIntake before, CarbIntake after) =>
            (before.Carbs, before.CarbTime, before.AbsorptionTime) != (after.Carbs, after.CarbTime, after.AbsorptionTime)
            || (!V4TreatmentChanges.IsOfAConnector(after.DataSource)
                && (before.FatGrams, before.ProteinGrams) != (after.FatGrams, after.ProteinGrams)),
        (TempBasal before, TempBasal after) =>
            (before.ExtendedBolusRate, before.EndMills) != (after.ExtendedBolusRate, after.EndMills),
        _ => true,
    };

    /// <summary>The records kept since the last call.</summary>
    public LinkedCopies Take() => new(
        ByModel(Drain(_hidden)), ByModel(Drain(_joined)), ByModel(Drain(_inserted)), ByModel(Drain(_deleted)), Ids(Drain(_deletedCopies)),
        DrainResized())
    {
        Outranked = Ids(Drain(_outranked)),
        Dosed = Ids(Drain(_dosed)),
        DeletedRows = Drain(_deletedRows),
        ChangedSpans = [.. Drain(_changedSpans).DistinctBy(row => row.Id)],
        Regrouped = DrainRegrouped(),
        Activities = DrainKeys(_activities),
        DeletedActivities = DrainKeys(_deletedActivities),
    };

    private static List<TKey> DrainKeys<TKey>(ConcurrentDictionary<TKey, byte> kept) where TKey : notnull =>
        [.. kept.Keys.Where(key => kept.TryRemove(key, out _))];

    private List<RegroupedRecord> DrainRegrouped()
    {
        var first = new Dictionary<Guid, RegroupedRecord>();
        while (_regrouped.TryDequeue(out var record))
            first.TryAdd(record.Id, record);
        return [.. first.Values];
    }

    private static List<V4TreatmentChanges.Row> Drain(ConcurrentQueue<V4TreatmentChanges.Row> kept)
    {
        var taken = new List<V4TreatmentChanges.Row>();
        while (kept.TryDequeue(out var row))
            taken.Add(row);
        return taken;
    }

    /// <summary>The first state of each row, which is what clients hold.</summary>
    private List<IV4Record> DrainResized()
    {
        var first = new Dictionary<Guid, IV4Record>();
        while (_resized.TryDequeue(out var record))
            first.TryAdd(record.Id, record);
        return [.. first.Values];
    }

    private static double? AmountOf(IV4Record record) => record switch
    {
        Bolus bolus => bolus.Insulin,
        CarbIntake carbs => carbs.Carbs,
        _ => null,
    };

    public static Guid? RowOf(object record) => record switch
    {
        IV4Record { Id: var id } => id,
        StateSpan { RecordId: var id } => id,
        _ => null,
    };

    private static HashSet<(Type Model, Guid Id)> Drain(ConcurrentQueue<(Type Model, Guid Id)> kept)
    {
        var taken = new HashSet<(Type Model, Guid Id)>();
        while (kept.TryDequeue(out var record))
            taken.Add(record);
        return taken;
    }

    private static ILookup<Type, Guid> ByModel(IEnumerable<(Type Model, Guid Id)> records) =>
        records.ToLookup(record => record.Model, record => record.Id);

    private static IReadOnlySet<Guid> Ids(IEnumerable<(Type Model, Guid Id)> records) =>
        records.Select(record => record.Id).ToHashSet();
}
