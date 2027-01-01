using System.Runtime.ExceptionServices;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>The decomposition of a batch of treatments, with what each treatment wrote.</summary>
internal sealed class TreatmentDecomposition : GroupedDecomposition
{
    private readonly Dictionary<int, Exception> _rejected = [];
    private readonly HashSet<int> _wroteNothing = [];
    private readonly Dictionary<int, StateSpanCategory> _spansKept = [];
    private readonly HashSet<int> _invalidated = [];
    private readonly Dictionary<int, Guid?> _heldFoodLogs = [];
    private readonly SortedSet<int> _withoutDose = [];

    /// <summary>
    /// The treatments refused for their data, by batch index, with the refusal: a
    /// <see cref="Core.Contracts.Treatments.TreatmentMappingException"/>, or a store refusal
    /// (<see cref="Infrastructure.Data.StoreRefusal"/>), in which case its other records may be stored.
    /// </summary>
    public IReadOnlyDictionary<int, Exception> Rejected => _rejected;

    internal void Reject(int index, Exception refusal) => _rejected.TryAdd(index, refusal);

    /// <summary>
    /// The treatments, by batch index, whose span was left out for the one stored under their id, with the category that
    /// one is stored in (<see cref="Core.Contracts.Repositories.StateSpanUpsert.Kept"/>). Their other records are stored.
    /// </summary>
    public IReadOnlyDictionary<int, StateSpanCategory> SpansKept => _spansKept;

    internal void KeepSpan(int index, StateSpanCategory stored) => _spansKept[index] = stored;

    /// <summary>Whether the treatment at <paramref name="index"/> stores nothing by design: refused, or writing nothing of its own.</summary>
    public bool StoresNothing(int index) => _rejected.ContainsKey(index) || _wroteNothing.Contains(index);

    /// <summary>Rethrows the refusal of the treatment at <paramref name="index"/>, for a caller that wrote it alone.</summary>
    public void ThrowIfRejected(int index)
    {
        if (_rejected.TryGetValue(index, out var refusal))
            ExceptionDispatchInfo.Capture(refusal).Throw();
    }

    /// <summary>
    /// The treatments, by batch index, an uploader sent with a dose that cannot be read
    /// (<see cref="Core.Models.UnreadDoseFields.LeftOut"/>), which the write left out. One that is
    /// <see cref="Rejected"/> stores nothing beside it.
    /// </summary>
    public IReadOnlyCollection<int> WithoutDose => _withoutDose;

    internal void LeaveDoseOut(int index) => _withoutDose.Add(index);

    /// <summary>
    /// Marks a treatment that writes nothing of its own: one Nocturne does not store, one held by a temp
    /// basal, or one uploaded with <c>isValid: false</c>, which leaves nothing live.
    /// </summary>
    internal void WritesNothing(int index) => _wroteNothing.Add(index);

    /// <summary>
    /// The treatments, by batch index, uploaded with <c>isValid: false</c> under the id of a live
    /// treatment, which they deleted.
    /// </summary>
    public IReadOnlyCollection<int> Invalidated => _invalidated;

    internal void Invalidate(int index) => _invalidated.Add(index);

    /// <summary>
    /// The treatments, by batch index, that are nothing but a food log reads no longer serve
    /// (<see cref="FoodLogCarbHolds"/>), with the id of the served row the write replaced, or null when an earlier one
    /// had. To a client of the legacy API each is deleted.
    /// </summary>
    public IReadOnlyDictionary<int, Guid?> HeldFoodLogs => _heldFoodLogs;

    internal void Hold(int index, Guid? replaced)
    {
        _heldFoodLogs[index] = replaced;
        WritesNothing(index);
    }

    /// <summary>
    /// Takes in what <paramref name="earlier"/> wrote of the treatments at <paramref name="indices"/>, versions of
    /// <paramref name="legacyIds"/> whose later version this decomposition refused. What a refused version did store of
    /// an id is replaced by what the earlier one left of it. When the earlier write stopped part-way, no id is given, and
    /// only the rows it wrote again are replaced.
    /// </summary>
    internal void TakeEarlierVersions(
        IReadOnlyList<int> indices, IReadOnlySet<string> legacyIds, TreatmentDecomposition earlier)
    {
        var createdBefore = CreatedRecords.Select(RowOf).OfType<Guid>().ToHashSet();
        var rewritten = earlier.StoredRecords.Select(RowOf).OfType<Guid>().ToHashSet();
        bool IsReplaced(object record) =>
            (RowOf(record) is { } row && rewritten.Contains(row)) || (LegacyIdOf(record) is { } id && legacyIds.Contains(id));
        foreach (var records in new[] { CreatedRecords, UpdatedRecords, UnchangedRecords })
            records.RemoveAll(IsReplaced);

        // A row the refused version created is new to the client, whatever the earlier one then did to it.
        bool IsNew(object record) => RowOf(record) is { } row && createdBefore.Contains(row);
        CreatedRecords.AddRange(earlier.CreatedRecords.Concat(earlier.UpdatedRecords.Concat(earlier.UnchangedRecords).Where(IsNew)));
        UpdatedRecords.AddRange(earlier.UpdatedRecords.Where(r => !IsNew(r)));
        UnchangedRecords.AddRange(earlier.UnchangedRecords.Where(r => !IsNew(r)));

        foreach (var (span, owner) in earlier.SpanOwners)
            SpanOwners[span] = owner;
        foreach (var (record, owner) in earlier.RecordOwners)
            RecordOwners[record] = owner;
        HeldByAnother.AddRange(earlier.HeldByAnother);
        SkippedDeleted += earlier.SkippedDeleted;
        SkippedUnsupported += earlier.SkippedUnsupported;
        SkippedEmptyDoses += earlier.SkippedEmptyDoses;
        SkippedUnreadDoses += earlier.SkippedUnreadDoses;

        if (earlier.Groups.Count == indices.Count)
        {
            Guid[] groups = [.. Groups];
            for (var i = 0; i < indices.Count; i++)
                groups[indices[i]] = earlier.Groups[i];
            Begin(groups);
        }

        foreach (var (index, refusal) in earlier._rejected)
            Reject(indices[index], refusal);
        foreach (var (index, replaced) in earlier._heldFoodLogs)
            _heldFoodLogs[indices[index]] = replaced;
        foreach (var (index, stored) in earlier._spansKept)
            KeepSpan(indices[index], stored);
        _wroteNothing.UnionWith(earlier._wroteNothing.Select(i => indices[i]));
        _invalidated.UnionWith(earlier._invalidated.Select(i => indices[i]));
    }

    private static Guid? RowOf(object record) => record switch
    {
        IV4Record v4 => v4.Id,
        StateSpan span => span.RecordId,
        _ => null,
    };

    private static string? LegacyIdOf(object record) => record switch
    {
        IV4Record v4 => v4.LegacyId,
        StateSpan span => span.OriginalId,
        _ => null,
    };

    /// <summary>
    /// The batch indices of the treatments that leave a record stored, as <see cref="Of"/> reports them:
    /// created, updated or unchanged. Each call walks every record once, so a caller testing many
    /// treatments calls it once.
    /// </summary>
    public IReadOnlySet<int> Stored()
    {
        var groups = StoredRecords.Select(GroupOf).OfType<Guid>().ToHashSet();
        return Enumerable.Range(0, Groups.Count).Where(i => !StoresNothing(i) && groups.Contains(Groups[i])).ToHashSet();
    }

    /// <summary>
    /// What the treatment at <paramref name="index"/> leaves stored, as a decomposition of its own: the
    /// records of its group, which a re-send of its legacy id in the same batch shares.
    /// </summary>
    public DecompositionResult Of(int index)
    {
        var of = new DecompositionResult { CorrelationId = index < Groups.Count ? Groups[index] : null };
        if (_rejected.ContainsKey(index) || _wroteNothing.Contains(index) || of.CorrelationId is not { } group)
            return of;

        of.CreatedRecords.AddRange(CreatedRecords.Where(r => GroupOf(r) == group));
        of.UpdatedRecords.AddRange(UpdatedRecords.Where(r => GroupOf(r) == group));
        of.UnchangedRecords.AddRange(UnchangedRecords.Where(r => GroupOf(r) == group));
        return of;
    }
}
