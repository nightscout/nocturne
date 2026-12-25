using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Whose the end of a written span is.</summary>
internal enum SpanEndBy
{
    /// <summary>An uploader's, which restates the whole span: supersession still cuts it short.</summary>
    Upload,

    /// <summary>A fold's, which hands back the spans it read: an end it left as stored is the stored one.</summary>
    Fold,

    /// <summary>A person's: a new end wins over supersession, and the stored end, or none, leaves a superseded one.</summary>
    Person,
}

/// <summary>
/// Saves the spans one write takes and settles them with their neighbours. The writer maps each row and says
/// which span it takes and whose the end is (<see cref="Take"/>). What the rows must release and end is worked
/// out from the rows as they were given (<see cref="SaveAsync"/>).
/// </summary>
/// <remarks>
/// A writer that maps every row before it takes any has each end judged against its superseder where the write
/// leaves it. One that maps and takes in turn has it judged as a save per span would.
/// </remarks>
/// <param name="ctx">The context that tracks the rows.</param>
/// <param name="rows">The live stored rows the write may take, tracked and not yet written to.</param>
/// <param name="superseders">The spans those name, as stored (<see cref="StateSpanSupersessionExtensions.SupersedersAsync"/>).</param>
internal sealed class StateSpanSettlement(
    NocturneDbContext ctx,
    IReadOnlyCollection<StateSpanEntity> rows,
    IReadOnlyDictionary<Guid, StateSpanEntity> superseders)
{
    private readonly Dictionary<Guid, StateSpanEntity> _rows = rows.ToDictionary(r => r.Id);

    private readonly Dictionary<Guid, StateSpanEntity> _before = rows.ToDictionary(
        r => r.Id, r => (StateSpanEntity)ctx.Entry(r).OriginalValues.ToObject());

    private readonly Dictionary<StateSpanEntity, StateSpan> _taken = new(ReferenceEqualityComparer.Instance);

    private readonly HashSet<Guid> _endHidden = [];

    private readonly HashSet<Guid> _written = [];

    /// <summary>
    /// Gives <paramref name="row"/>, a stored row with every other field of <paramref name="sent"/> already
    /// mapped onto it or one the write adds, the end and pointer the write leaves it (<see cref="EndTaken"/>).
    /// </summary>
    public void Take(StateSpanEntity row, StateSpan sent, SpanEndBy by)
    {
        var stored = row.SupersededById is { } named ? superseders.GetValueOrDefault(named) : null;
        var current = row.SupersededById is { } pointer ? _rows.GetValueOrDefault(pointer) ?? stored : null;
        var leftLine = _before.TryGetValue(row.Id, out var before) && LeftLine(before, row);
        (row.EndTimestamp, row.SupersededById) = EndTaken(row, sent, by, leftLine, stored, current);
        _taken[row] = sent;
    }

    /// <summary>
    /// Saves the taken rows and settles them, in one transaction. The copies of one event first end together
    /// (<see cref="StateSpanSupersessionExtensions.EndCopiesTogetherAsync"/>). Each stored row that moved
    /// (<see cref="Moved"/>), and each copy that now ends nothing, then releases the spans it superseded
    /// (<see cref="StateSpanSupersessionExtensions.ReopenSupersededAsync"/>) while the store still holds the
    /// start it ended them at. After the save, every row of an exclusive category that the write changed, and
    /// every span it may now succeed, ends at its first live successor
    /// (<see cref="StateSpanSupersessionExtensions.SupersedeByArrivedAsync"/>). The tracked spans are left as stored.
    /// </summary>
    /// <remarks>
    /// A tracked span the release wrote takes the release's end and pointer when the write left both as it
    /// read them. Otherwise the write's, which <see cref="Take"/> judged against the superseder the span named
    /// before the release, are written over the release's.
    /// <para>
    /// The save runs with the caller's history clamp lifted (<see cref="HistoryClampLiftExtensions"/>): the rows
    /// it writes were read under the clamp or by a key the writer sent, and one may now end before the window.
    /// </para>
    /// </remarks>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="check">Judges the rows once their ends are final, and throws to leave the store as it was.</param>
    /// <param name="beforeSave">
    /// Runs just before the save, in its transaction and with the clamp lifted as for the save, and throws to leave the
    /// store as it was.
    /// </param>
    /// <returns>
    /// The neighbours the settle changed, as stored, by start: the spans it released, ended or moved that the
    /// write did not take. They are read under the caller's own history clamp, so one it hides is not among them.
    /// </returns>
    public async Task<IReadOnlyList<StateSpanEntity>> SaveAsync(
        CancellationToken ct, Action? check = null, Func<CancellationToken, Task>? beforeSave = null)
    {
        HashSet<Guid> moved = [.. _taken.Keys
            .Where(r => _before.TryGetValue(r.Id, out var before) && Moved(before, r))
            .Select(r => r.Id)];
        // The release passes over a span that itself moved, so its end would stay where its superseder started.
        foreach (var row in _taken.Keys.Where(r => moved.Contains(r.Id)))
        {
            if (row.SupersededById is { } by && _before.TryGetValue(by, out var superseder)
                && LeftBehind(row, superseder, _rows[by]))
                (row.EndTimestamp, row.SupersededById) = (null, null);
        }

        _written.UnionWith(_taken.Keys.Where(Writes).Select(r => r.Id));
        Guid[] arrived = [.. _taken.Keys
            .Where(r => StateSpanSuccession.ExclusiveCategories.Contains(r.Category) && _written.Contains(r.Id))
            .Select(r => r.Id)];
        List<StateSpanEntity> ending = [.. ctx.ChangeTracker.Entries<StateSpanEntity>()
            .Where(e => e.Property(s => s.EndTimestamp).OriginalValue is null && e.Entity.EndTimestamp is not null)
            .Select(e => e.Entity)];
        List<StateSpanEntity> reopened = [.. ctx.ChangeTracker.Entries<StateSpanEntity>()
            .Where(e => e.Property(s => s.EndTimestamp).OriginalValue is not null && e.Entity.EndTimestamp is null)
            .Select(e => e.Entity)];
        if (moved.Count == 0 && arrived.Length == 0 && ending.Count == 0 && reopened.Count == 0)
        {
            // Stryker disable once Statement : only PostgreSQL hides a row from the writer; HistoryClampedResendIntegrationTests and StateSpanSupersessionClampTests pin the refusal, which Stryker.NET does not run
            check?.Invoke();
            await SaveLiftedAsync(beforeSave, ct);
            return [];
        }

        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            _endHidden.Clear();
            _written.Clear();
            var endingNothing = await ctx.EndCopiesTogetherAsync(ending, reopened, token);
            _written.UnionWith(_taken.Keys.Where(Writes).Select(r => r.Id));
            HashSet<Guid> changed = [.. ctx.ChangeTracker.Entries<StateSpanEntity>()
                .Where(e => e.State == EntityState.Modified)
                .Select(e => e.Entity.Id)];
            var released = await ctx.ReopenSupersededAsync(
                [.. moved, .. endingNothing], StateSpanSupersessionExtensions.ReleaseCause.Rewritten, token);
            ctx.TakeReleased(released);
            await SaveLiftedAsync(beforeSave, token);
            var settled = await ctx.SupersedeByArrivedAsync(arrived, asGiven: false, token);
            ctx.AcceptWrittenEnds(settled, [.. ctx.ChangeTracker.Entries<StateSpanEntity>().Select(e => e.Entity)]);
            // Stryker disable once Statement : only PostgreSQL hides a row from the writer; HistoryClampedResendIntegrationTests and StateSpanSupersessionClampTests pin the refusal, which Stryker.NET does not run
            check?.Invoke();

            changed.UnionWith(released.Keys);
            changed.UnionWith(settled.Keys);
            _written.UnionWith(released.Keys);
            _written.UnionWith(settled.Keys);
            changed.ExceptWith(_taken.Keys.Select(r => r.Id));
            Dictionary<Guid, Guid> endedBy = ctx.HistoryClamped
                ? _taken.Keys
                    .Where(r => r.SupersededById is not null && (released.ContainsKey(r.Id) || settled.ContainsKey(r.Id)))
                    .ToDictionary(r => r.Id, r => r.SupersededById!.Value)
                : [];
            var readable = await ReadableAsync([.. changed.Union(endedBy.Values)], token);
            var readableIds = readable.Select(s => s.Id).ToHashSet();
            _endHidden.UnionWith(endedBy.Where(e => !readableIds.Contains(e.Value)).Select(e => e.Key));
            List<StateSpanEntity> neighbours = [.. readable.Where(s => changed.Contains(s.Id))];
            return neighbours;
        }, ct: ct);
    }

    private Task<int> SaveLiftedAsync(Func<CancellationToken, Task>? beforeSave, CancellationToken ct)
    {
        // A span that a writer with the whole history gives an end is in the window, if it is, by that end. A clamped
        // writer's job gives one an end only because of what that writer took away.
        if (!ctx.HistoryClamped)
        {
            foreach (var row in _taken.Keys)
            {
                var entry = ctx.Entry(row);
                var end = entry.Property(s => s.EndTimestamp);
                if (entry.State == EntityState.Modified && end.IsModified)
                    row.ReopenedIntoWindow = ClampedWriteScope.IsOpen
                        && WithheldSpanSources.ReopenedIntoWindow(ctx, end.OriginalValue, row.ReopenedIntoWindow, row.EndTimestamp);
            }
        }

        if (beforeSave is null)
            return ctx.WriteWithHistoryClampLiftedAsync(ctx.SaveChangesAsync, ct);

        return ctx.ExecuteInTransactionAsync(
            token => ctx.WriteWithHistoryClampLiftedAsync(
                async lifted =>
                {
                    await beforeSave(lifted);
                    return await ctx.SaveChangesAsync(lifted);
                },
                token),
            ct: ct);
    }

    /// <summary>
    /// What is published for a row the write took, once saved, and what the writer is answered but for the source it may
    /// not know (<see cref="WithheldSpanSources.AsAnswered"/>): the row as stored.
    /// A row the settle ended at a span a history-clamped writer cannot read has the end it sent and no pointer,
    /// since the stored ones are that span's start and id. A sent end before the row's start, which the write
    /// opened, is answered as none.
    /// </summary>
    public StateSpan Answer(StateSpanEntity row) =>
        Answer(row, _endHidden.Contains(row.Id), _taken.GetValueOrDefault(row)?.EndTimestamp);

    /// <inheritdoc cref="Answer(StateSpanEntity)"/>
    /// <param name="row">The row, as stored.</param>
    /// <param name="endHidden">Whether its end is the start of a span the reader's clamp hides.</param>
    /// <param name="ownEnd">The end answered in its place.</param>
    internal static StateSpan Answer(StateSpanEntity row, bool endHidden, DateTime? ownEnd)
    {
        var span = StateSpanMapper.ToDomainModel(row);
        if (endHidden)
            (span.EndTimestamp, span.SupersededById) = (ownEnd < row.StartTimestamp ? null : ownEnd, null);
        return span;
    }

    /// <summary>
    /// Whether the save or the settle changed <paramref name="row"/>, a row the write took, beside its stamps: a
    /// row sent as stored can still be ended or released by another row of the write.
    /// </summary>
    public bool Wrote(StateSpanEntity row) => _written.Contains(row.Id);

    private bool Writes(StateSpanEntity row)
    {
        var entry = ctx.Entry(row);
        return entry.State == EntityState.Added || !NocturneDbContext.WritesNothing(entry);
    }

    private async Task<IReadOnlyList<StateSpanEntity>> ReadableAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];

        await ctx.PlanForEachArrayAsync(ids.Length, ct);
        return await ctx.StateSpans.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Whether a stored row, <paramref name="before"/> the write, no longer ends what it ended: it is of an
    /// exclusive category and its start, category or pump-mode line changed, or it now ends nothing
    /// (<see cref="StateSpanSuccession.EndsNothing"/>).
    /// </summary>
    internal static bool Moved(StateSpanEntity before, StateSpanEntity after) =>
        (StateSpanSuccession.ExclusiveCategories.Contains(before.Category)
            && (before.StartTimestamp != after.StartTimestamp || LeftLine(before, after)))
        || (!StateSpanSuccession.EndsNothing(before) && StateSpanSuccession.EndsNothing(after));

    /// <summary>Whether a write moved a row to another category or, in PumpMode, another line (<see cref="StateSpanSuccession.Key"/>).</summary>
    internal static bool LeftLine(StateSpanEntity before, StateSpanEntity after) =>
        StateSpanSuccession.Key(before.Category, before.State, default) != StateSpanSuccession.Key(after.Category, after.State, default);

    /// <summary>
    /// Whether <paramref name="row"/> still ends where <paramref name="before"/>, the superseder it names,
    /// started, though the write moved that start to <paramref name="after"/>'s.
    /// </summary>
    internal static bool LeftBehind(StateSpanEntity row, StateSpanEntity before, StateSpanEntity after) =>
        row.SupersededById == before.Id
        && row.EndTimestamp == before.StartTimestamp
        && after.StartTimestamp != before.StartTimestamp;

    /// <summary>
    /// The end and pointer a written row takes. A person's new end is final. An end supersession gave is not:
    /// a fold or a person that hands it back keeps it while the superseder still starts there and follows the
    /// row, keeps the time alone when the row left its line, where no span would end it again, and else opens
    /// the row for the settle to end. Any other end is an upload's (<see cref="UploadedEnd"/>). A person's row that
    /// now starts after an end the store gave it opens too when its category is exclusive, whatever its line, and
    /// so does one whose superseder the history clamp hides, since whether that span gave the end cannot be read.
    /// In any other category it keeps the end, for the edit to be refused. An upload with no end keeps the stored
    /// one of a category with a <see cref="StateSpanLongestRun"/>: its sources do not always send the end, so none
    /// does not say that the span is open, and the stored one can be a person's.
    /// </summary>
    /// <param name="row">The row, mapped, with the end and pointer it had before the write.</param>
    /// <param name="sent">The span it takes.</param>
    /// <param name="by">Whose the end is.</param>
    /// <param name="leftLine">Whether the write moved the row off its line (<see cref="LeftLine"/>).</param>
    /// <param name="storedSuperseder">The span the row names, as stored, or null.</param>
    /// <param name="superseder">The span the row names, as it now stands, or null.</param>
    internal static (DateTime? End, Guid? SupersededById) EndTaken(
        StateSpanEntity row, StateSpan sent, SpanEndBy by, bool leftLine,
        StateSpanEntity? storedSuperseder, StateSpanEntity? superseder)
    {
        var supersededEnd = StateSpanSupersessionExtensions.SupersededEnd(row, storedSuperseder);
        if (by == SpanEndBy.Upload && sent.EndTimestamp is null && row.EndTimestamp >= row.StartTimestamp
            && EnumNames.TryParseDefined<StateSpanCategory>(row.Category, out var category)
            && StateSpanLongestRun.Of(category) is not null)
            return (row.EndTimestamp, row.SupersededById);
        if (by == SpanEndBy.Upload)
            return UploadedEnd(row, sent, supersededEnd, superseder);

        var handedBack = sent.EndTimestamp == row.EndTimestamp
            || (by == SpanEndBy.Person && sent.EndTimestamp is null && row.SupersededById is not null);
        if (handedBack)
        {
            var reopens = StateSpanSuccession.ExclusiveCategories.Contains(row.Category);
            var endMayBeSuperseders = supersededEnd is not null || (row.SupersededById is not null && storedSuperseder is null);
            if (by == SpanEndBy.Person && reopens && endMayBeSuperseders && sent.EndTimestamp < row.StartTimestamp)
                return (null, null);
            if (supersededEnd is null
                || (superseder?.StartTimestamp == supersededEnd && StateSpanSuccession.Follows(row, sent.Metadata, superseder!)))
                return (row.EndTimestamp, row.SupersededById);
            return (leftLine ? sent.EndTimestamp : null, null);
        }

        return by == SpanEndBy.Person
            ? (sent.EndTimestamp, null)
            : UploadedEnd(row, sent, supersededEnd, superseder);
    }

    /// <summary>
    /// The end and pointer a stored span keeps when an upload rewrites it. The uploaded end, unless the
    /// span had a superseded end and the upload still reaches the span that gave it
    /// (<see cref="StateSpanSuccession.Follows"/>, at that span's start as it now stands). Then it keeps
    /// that end, or, when that span has moved, it is left open with no pointer, for the settle to end at
    /// its first successor. An uploaded end at or before the superseder's start is the upload's own.
    /// </summary>
    private static (DateTime? End, Guid? SupersededById) UploadedEnd(
        StateSpanEntity row, StateSpan uploaded, DateTime? supersededEnd, StateSpanEntity? superseder)
    {
        if (supersededEnd is not { } ended || superseder is null
            || !StateSpanSuccession.Follows(row, uploaded.Metadata, superseder)
            || uploaded.EndTimestamp <= superseder.StartTimestamp)
            return (uploaded.EndTimestamp, null);

        return superseder.StartTimestamp == ended ? (ended, superseder.Id) : (null, null);
    }
}
