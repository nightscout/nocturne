using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// The rule that ends an open span of an exclusive category at the next stored span it conflicts with.
/// Every write that moves supersession applies it through <see cref="Extensions.StateSpanSupersessionExtensions"/>:
/// an upload, a fold, the delete and the restore of a superseder, and a replace.
/// </summary>
internal static class StateSpanSuccession
{
    /// <summary>
    /// Categories where only one span can be active at a time.
    /// When a new span is inserted in one of these categories, any existing open spans are closed.
    /// </summary>
    internal static readonly HashSet<string> ExclusiveCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(StateSpanCategory.Override),
        nameof(StateSpanCategory.TemporaryTarget),
        nameof(StateSpanCategory.PumpMode),
        nameof(StateSpanCategory.Motion),
    };

    /// <summary>Stored spans read per open span, the nearest first, as its successor candidates.</summary>
    internal const int Candidates = 10;

    /// <summary>Spans whose neighbours one statement reads.</summary>
    internal const int LookupsPerStatement = 200;

    /// <summary>
    /// Whether a span of <paramref name="category"/> conflicts only with spans of its line
    /// (<see cref="PumpModeLines"/>): in PumpMode a loop mode and a suspension can overlap. Other exclusive
    /// categories conflict whatever their state.
    /// </summary>
    internal static bool LineScoped(string category) =>
        string.Equals(category, nameof(StateSpanCategory.PumpMode), StringComparison.OrdinalIgnoreCase);

    /// <summary>A span can follow only spans of its category, and in PumpMode only of its line.</summary>
    internal static (string Category, PumpModeLine? Line, DateTime Start) Key(string category, string? state, DateTime start) =>
        (category, LineScoped(category) ? PumpModeLines.Of(state) : null, start);

    /// <summary>
    /// Whether <paramref name="later"/> is a live span that ends <paramref name="open"/>, whose metadata
    /// is <paramref name="metadata"/>.
    /// </summary>
    internal static bool Follows(
        StateSpanEntity open, IDictionary<string, object>? metadata, StateSpanEntity later) =>
        later.DeletedAt == null
        && string.Equals(later.Category, open.Category, StringComparison.Ordinal)
        && later.StartTimestamp > open.StartTimestamp
        && (!LineScoped(open.Category) || PumpModeLines.OnOneLine(later.State, open.State))
        && !EndsNothing(later)
        && Supersedes(open, metadata, later);

    /// <summary>
    /// Whether <paramref name="span"/> is a PumpMode span that ends at its own start, which
    /// <see cref="Follows"/> lets end no other span. The pump-mode folds end a span dated ahead of the
    /// clock that way, and it must not cut short the real span that took its place. A write that makes a
    /// span so releases the spans it ended (<see cref="Extensions.StateSpanSupersessionExtensions.SaveUploadAsync"/>).
    /// </summary>
    internal static bool EndsNothing(StateSpanEntity span) =>
        LineScoped(span.Category) && span.EndTimestamp == span.StartTimestamp;

    /// <summary>
    /// Whether <paramref name="entity"/> ends <paramref name="other"/> in an exclusive category.
    /// Loop uploads one override as a treatment and as devicestatus snapshots, so a treatment span
    /// and a devicestatus span of the same override do not end each other. Two spans of one kind
    /// do, even of the same preset and whatever their sources.
    /// </summary>
    internal static bool Supersedes(
        StateSpanEntity entity, IDictionary<string, object>? metadata, StateSpanEntity other) =>
        !string.Equals(entity.Category, nameof(StateSpanCategory.Override), StringComparison.OrdinalIgnoreCase)
        || !metadata.IsSameOverrideAs(MapperHelpers.DeserializeJson<Dictionary<string, object>>(other.MetadataJson));

    /// <summary>
    /// Whether a settle may rewrite the end of <paramref name="span"/>: it is open, or its end is the one
    /// supersession gave it (<paramref name="superseders"/> names the spans as stored).
    /// </summary>
    internal static bool IsMovable(StateSpanEntity span, IReadOnlyDictionary<Guid, StateSpanEntity> superseders) =>
        span.EndTimestamp == null || Extensions.StateSpanSupersessionExtensions.SupersededEnd(span, superseders) is not null;

    /// <summary>
    /// Whether releasing the span <paramref name="span"/> names as its superseder, which started at
    /// <paramref name="supersederStart"/>, reopens it. A span ended elsewhere only loses its pointer.
    /// </summary>
    internal static bool EndsAtSuperseder(StateSpanEntity span, DateTime supersederStart) =>
        span.EndTimestamp == supersederStart;

    /// <summary>
    /// The end a span released by the removal of <paramref name="removed"/>, which ended it, lasts no later
    /// than, or null when it reopens. In PumpMode a superseder's own end, one neither supersession gave it
    /// nor at its own start (<see cref="EndsNothing"/>), records the pump leaving that state, which ended
    /// the released span too. A superseder ended by a span <paramref name="removedIds"/> also names is
    /// followed to that span, so a chain removed at once still yields the end of its own at its tail. A
    /// superseder ended by a span that stays leaves the released span to end at that span. In other
    /// categories a span's end is its own duration, no fact about the span it cut, so that span reopens.
    /// The end is not a supersession end: it carries no pointer, and a restore of
    /// <paramref name="removed"/> or a later arrival does not move it (<see cref="IsMovable"/>).
    /// </summary>
    /// <param name="removed">The released span's superseder, as stored.</param>
    /// <param name="superseders">The span each superseder along the chain names, as stored, by its id.</param>
    /// <param name="removedIds">Every span removed with <paramref name="removed"/>.</param>
    internal static DateTime? RemovedSupersederEnd(
        StateSpanEntity removed,
        IReadOnlyDictionary<Guid, StateSpanEntity> superseders,
        IReadOnlySet<Guid> removedIds)
    {
        var seen = new HashSet<Guid>();
        for (var span = removed;
             LineScoped(span.Category) && span.EndTimestamp is not null && !EndsNothing(span) && seen.Add(span.Id);
             span = superseders[span.SupersededById!.Value])
        {
            if (Extensions.StateSpanSupersessionExtensions.SupersededEnd(span, superseders) is null)
                return span.EndTimestamp;
            if (!removedIds.Contains(span.SupersededById!.Value))
                return null;
        }

        return null;
    }

    /// <summary>The end and pointer a span takes when <paramref name="successor"/> is its first live successor, or open when it has none.</summary>
    internal static (DateTime? End, Guid? SupersededById) EndAt(StateSpanEntity? successor) =>
        successor is null ? (null, null) : (successor.StartTimestamp, successor.Id);

    /// <summary>
    /// The end and pointer a span that lasts no later than <paramref name="endsBy"/> takes: that end with no
    /// pointer when <paramref name="successor"/> starts no earlier, else <see cref="EndAt(StateSpanEntity?)"/>.
    /// </summary>
    internal static (DateTime? End, Guid? SupersededById) EndAt(StateSpanEntity? successor, DateTime? endsBy)
    {
        var end = TimeBounds.Earlier(endsBy, successor?.StartTimestamp);
        return end == endsBy ? (end, null) : EndAt(successor);
    }

    /// <summary>
    /// The first of <paramref name="candidates"/>, in order, that is <paramref name="eligible"/> and
    /// <see cref="Follows"/> <paramref name="open"/>.
    /// </summary>
    internal static StateSpanEntity? FirstFollowing(
        StateSpanEntity open,
        IDictionary<string, object>? metadata,
        IEnumerable<StateSpanEntity> candidates,
        Func<StateSpanEntity, bool> eligible) =>
        candidates.Where(eligible).FirstOrDefault(s => Follows(open, metadata, s));

    /// <summary>
    /// Whether a span starts before one of <paramref name="arrived"/> on its line (<see cref="Key"/>) and is
    /// open or ends after that one's start: the spans an arrived span may now end.
    /// </summary>
    internal static Func<StateSpanEntity, bool> Reaches(IEnumerable<StateSpanEntity> arrived)
    {
        var startsByLine = arrived
            .GroupBy(s => (s.Category, Key(s.Category, s.State, default).Line))
            .ToDictionary(
                line => line.Key,
                line => line.Select(s => s.StartTimestamp).Distinct().Order().ToArray());
        return span => startsByLine.TryGetValue(
                   (span.Category, Key(span.Category, span.State, default).Line), out var starts)
               && StartsWithin(starts, span.StartTimestamp, span.EndTimestamp);
    }

    /// <summary>Whether a start in the sorted <paramref name="starts"/> lies after <paramref name="after"/> and before <paramref name="before"/>, if any.</summary>
    private static bool StartsWithin(DateTime[] starts, DateTime after, DateTime? before)
    {
        var index = Array.BinarySearch(starts, after);
        var next = index >= 0 ? index + 1 : ~index;
        return next < starts.Length && (before is null || starts[next] < before);
    }

    /// <summary>
    /// Per key, the first <see cref="Candidates"/> stored live spans a span of that key can follow,
    /// oldest first, by start then id: one statement per <see cref="LookupsPerStatement"/> keys.
    /// </summary>
    internal static async Task<Dictionary<(string Category, PumpModeLine? Line, DateTime Start), List<StateSpanEntity>>>
        LoadCandidatesAsync(
            NocturneDbContext db,
            IReadOnlyCollection<(string Category, PumpModeLine? Line, DateTime Start)> keys,
            CancellationToken cancellationToken)
    {
        var later = keys.ToDictionary(k => k, _ => new List<StateSpanEntity>());
        foreach (var chunk in keys.Chunk(LookupsPerStatement))
        {
            IQueryable<CandidateRow>? query = null;
            for (var i = 0; i < chunk.Length; i++)
            {
                var lookup = i;
                var rows = After(db, chunk[i], afterId: null)
                    .Take(Candidates)
                    .Select(s => new CandidateRow { Lookup = lookup, Span = s });
                query = query is null ? rows : query.Concat(rows);
            }

            foreach (var group in (await query!.ToListAsync(cancellationToken)).GroupBy(r => r.Lookup))
                later[chunk[group.Key]] = [.. group.Select(r => r.Span).OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id)];
        }

        return later;
    }

    /// <summary>
    /// The first stored span that <see cref="Follows"/> <paramref name="open"/> and is
    /// <paramref name="eligible"/>. Reads past <paramref name="candidates"/>, the ones
    /// <see cref="LoadCandidatesAsync"/> read for its key, only when every one was passed over and more may
    /// lie beyond them, from the last one's start and id on, so a span sharing its start is not skipped.
    /// </summary>
    internal static async Task<StateSpanEntity?> FirstStoredAsync(
        NocturneDbContext db,
        StateSpanEntity open,
        IDictionary<string, object>? metadata,
        List<StateSpanEntity> candidates,
        Func<StateSpanEntity, bool> eligible,
        CancellationToken cancellationToken)
    {
        var found = FirstFollowing(open, metadata, candidates, eligible);
        if (found is not null || candidates.Count < Candidates)
            return found;

        var last = candidates[^1];
        var further = After(db, Key(open.Category, open.State, last.StartTimestamp), last.Id);
        await foreach (var later in further.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (eligible(later) && Follows(open, metadata, later))
                return later;
        }

        return null;
    }

    /// <summary>
    /// The stored spans of <paramref name="key"/>'s line in (start, id) order: those starting after its
    /// start, or with <paramref name="afterId"/> given, after that position in the order. The same order
    /// serves PostgreSQL, whose uuid sorts bytewise, SQLite, whose text sorts the same, and
    /// <see cref="Guid.CompareTo(Guid)"/>.
    /// </summary>
    private static IQueryable<StateSpanEntity> After(
        NocturneDbContext db, (string Category, PumpModeLine? Line, DateTime Start) key, Guid? afterId)
    {
        var (category, line, start) = key;
        var spans = db.StateSpans.AsNoTracking().Where(s => s.Category == category);
        spans = afterId is { } id
            ? spans.Where(s => s.StartTimestamp >= start
                && (s.StartTimestamp > start || s.Id.CompareTo(id) > 0))
            : spans.Where(s => s.StartTimestamp > start);
        if (line is { } scoped)
            spans = spans.Where(OnLine(scoped));
        return spans.OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id);
    }

    /// <summary>Whether a stored span is on <paramref name="line"/>, as a query can translate it.</summary>
    internal static Expression<Func<StateSpanEntity, bool>> OnLine(PumpModeLine line)
    {
        var on = PumpModeLines.On(line);
        var span = Expression.Parameter(typeof(StateSpanEntity), "s");
        var state = Expression.Property(span, nameof(StateSpanEntity.State));
        return Expression.Lambda<Func<StateSpanEntity, bool>>(
            ReplacingExpressionVisitor.Replace(on.Parameters[0], state, on.Body), span);
    }

    /// <summary>Set by member initialisation, which EF can translate on both sides of a union.</summary>
    private sealed class CandidateRow
    {
        public int Lookup { get; init; }
        public StateSpanEntity Span { get; init; } = null!;
    }
}
