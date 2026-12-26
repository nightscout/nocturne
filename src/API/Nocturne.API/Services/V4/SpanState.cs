using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The spans a decomposer's folds read and write: those read before the batch and those the folds
/// open. A read span the folds change is written back by id; an opened one is upserted by its original
/// id, as a span written on its own would be.
/// </summary>
internal sealed class SpanState
{
    private readonly Dictionary<StateSpanCategory, List<StateSpan>> _byCategory;

    public SpanState(IEnumerable<StateSpan> read) =>
        _byCategory = read.GroupBy(s => s.Category).ToDictionary(g => g.Key, g => g.ToList());

    /// <summary>The spans of <paramref name="category"/>, read or opened.</summary>
    public List<StateSpan> this[StateSpanCategory category] =>
        _byCategory.TryGetValue(category, out var spans) ? spans : _byCategory[category] = [];

    public List<StateSpan> Opened { get; } = [];

    public List<StateSpan> Changed { get; } = [];

    public void Change(StateSpan span)
    {
        if (!Opened.Contains(span) && !Changed.Contains(span))
            Changed.Add(span);
    }

    /// <summary>
    /// An opened span takes the place in memory of the span already keyed to its original id, which
    /// the upsert overwrites in the store.
    /// </summary>
    public void Open(StateSpan span)
    {
        var category = this[span.Category];
        if (!string.IsNullOrEmpty(span.OriginalId))
            category.RemoveAll(s => s.OriginalId == span.OriginalId);
        category.Add(span);
        Opened.Add(span);
    }

    /// <summary>
    /// Opens a span the store will refuse, since a user-deleted row blocks it: it is written, so the refusal is
    /// counted, and the folds do not see it.
    /// </summary>
    public void OpenUnseen(StateSpan span) => Opened.Add(span);

    /// <summary>
    /// The read spans the folds changed, in one update by id, then the spans they opened, in one upsert
    /// in the order they were opened. An opened span a user-deleted row blocks wrote nothing and is
    /// counted in <see cref="DecompositionResult.SkippedDeleted"/>; one a row of another source holds wrote
    /// nothing and the store counted it (<see cref="StateSpanUpsert.HeldByAnotherSource"/>). Each written span takes the owner of
    /// the span it was written from.
    /// </summary>
    /// <param name="service">Performs the update and the upsert.</param>
    /// <param name="result">Receives each written span as created, updated or unchanged, and the count of those skipped.</param>
    /// <param name="owners">The owner of each span by instance; a written span is added under its source span's owner.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="refuse">
    /// Given, a span the store refuses is passed here and writes nothing, as
    /// <see cref="StoreRefusal.WriteEachRefusedAloneAsync{T, TResult}"/> says. Not given, a span the
    /// writer's history clamp refuses stays as stored, and any other refusal fails the write.
    /// </param>
    /// <param name="kept">
    /// Receives each opened span of an app's upload that wrote nothing, with the category of the stored span kept in its place.
    /// </param>
    public async Task WriteAsync(
        IStateSpanService service, DecompositionResult result, Dictionary<StateSpan, Guid> owners,
        WriteOrigin origin,
        CancellationToken ct, Action<StateSpan, DbUpdateException>? refuse = null,
        Action<StateSpan, StateSpanCategory>? kept = null)
    {
        if (Changed.Count > 0)
            await WriteEachRefusedAloneAsync(
                Changed, spans => service.UpdateStateSpansAsync(spans, origin, ct), FoldUpdated, refuse);

        if (Opened.Count > 0)
            await WriteEachRefusedAloneAsync(
                Opened, spans => service.UpsertStateSpansAsync(spans, origin, ct), FoldUpserted, refuse);

        void FoldUpdated(IReadOnlyList<StateSpan> spans, IReadOnlyList<StateSpan?> updated)
        {
            foreach (var (span, written) in spans.Zip(updated))
            {
                if (written is null)
                    continue;
                if (owners.TryGetValue(span, out var owner))
                    owners[written] = owner;
                result.UpdatedRecords.Add(written);
            }
        }

        void FoldUpserted(IReadOnlyList<StateSpan> spans, IReadOnlyList<StateSpanUpsert?> upserted)
        {
            foreach (var (span, upsert) in spans.Zip(upserted))
            {
                if (upsert is null or { HeldByAnotherSource: true })
                    continue;
                if (upsert.Kept is { } stored)
                {
                    if (UploadSpanLimit.Writable is not null)
                        kept?.Invoke(span, stored);
                    continue;
                }
                var (written, outcome, _) = upsert;
                var records = outcome switch
                {
                    UpsertOutcome.Created => result.CreatedRecords,
                    UpsertOutcome.Updated => result.UpdatedRecords,
                    UpsertOutcome.Unchanged => result.UnchangedRecords,
                    _ => null,
                };
                if (records is null)
                {
                    result.SkippedDeleted++;
                    continue;
                }
                if (owners.TryGetValue(span, out var owner))
                    owners[written] = owner;
                records.Add(written);
            }
        }
    }

    /// <summary>
    /// <see cref="StoreRefusal.WriteEachRefusedAloneAsync{T, TResult}"/> over <paramref name="spans"/>, each
    /// write folded as it lands, one that threw after its commit included, so a failure part way through
    /// the spans written one at a time keeps those before it.
    /// </summary>
    private static Task WriteEachRefusedAloneAsync<TWritten>(
        List<StateSpan> spans,
        Func<IReadOnlyList<StateSpan>, Task<IReadOnlyList<TWritten>>> write,
        Action<IReadOnlyList<StateSpan>, IReadOnlyList<TWritten?>> fold,
        Action<StateSpan, DbUpdateException>? refuse)
    {
        return refuse is null
            ? StoreRefusal.WriteEachRefusedAloneAsync(
                spans, WriteAndFoldAsync, reject: (_, _) => { }, refuses: ex => ex is HistoryClampRefusalException)
            : StoreRefusal.WriteEachRefusedAloneAsync(spans, WriteAndFoldAsync, refuse);

        async Task<IReadOnlyList<TWritten>> WriteAndFoldAsync(IReadOnlyList<StateSpan> these)
        {
            IReadOnlyList<TWritten> written;
            try
            {
                written = await write(these);
            }
            catch (Exception ex) when (CommittedWrite.TryGet<IReadOnlyList<TWritten>>(ex, out var committed))
            {
                fold(these, [.. committed]);
                throw;
            }

            fold(these, [.. written]);
            return written;
        }
    }
}
