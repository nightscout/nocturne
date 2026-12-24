using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The lookups behind <see cref="ILegacyKeyedRepository{TRecord}"/>'s wire-id resolution, over any
/// legacy-keyed table, so the tables a legacy treatment decomposes into resolve a pulled copy alike
/// whichever repository serves them.
/// </summary>
public static class LegacyWireIdLookups
{
    /// <summary>
    /// One range per form a UUID legacy id with <paramref name="objectId"/> as its 24-hex prefix is stored
    /// in: dashed and dashless, each in every case of <see cref="LegacyIdCase.LookupForms(string)"/>.
    /// </summary>
    /// <remarks>
    /// Each range spans one case of one form, so it is correct under any collation that orders
    /// same-case hex digits in hex order (C, libc and ICU all do). The prefix match only re-checks the
    /// rows a range admitted.
    /// </remarks>
    public static IEnumerable<Expression<Func<TEntity, bool>>> UuidPrefixRanges<TEntity>(string objectId)
        where TEntity : class, ILegacyIdentified
    {
        var dashed = string.Join('-', objectId[..8], objectId[8..12], objectId[12..16], objectId[16..20], objectId[20..]);

        Expression<Func<TEntity, bool>> InRange(string low, string high, int length)
        {
            var prefix = low[..^8];
            return e => e.LegacyId != null
                && string.Compare(e.LegacyId, low) >= 0
                && string.Compare(e.LegacyId, high) <= 0
                && e.LegacyId.Length == length
                && e.LegacyId.StartsWith(prefix);
        }

        foreach (var (form, length) in new[] { (dashed, 36), (objectId, 32) })
        {
            var lows = LegacyIdCase.LookupForms(form + "00000000");
            var highs = LegacyIdCase.LookupForms(form + "ffffffff");
            for (var i = 0; i < lows.Count; i++)
                yield return InRange(lows[i], highs[i], length);
        }
    }

    /// <summary>Whether <see cref="UuidPrefixRanges{TEntity}"/> of <paramref name="objectId"/> admits <paramref name="legacyId"/>.</summary>
    public static bool HasUuidPrefix(string legacyId, string objectId) =>
        legacyId.Length is 32 or 36
        && LegacyIdCase.Stored(legacyId) == legacyId
        && Guid.TryParse(legacyId, out var uuid)
        && MongoObjectId.FromGuid(uuid) == objectId;

    /// <summary>The rows any of <paramref name="predicates"/> keeps, as one predicate over one row.</summary>
    public static Expression<Func<TEntity, bool>> AnyOf<TEntity>(IEnumerable<Expression<Func<TEntity, bool>>> predicates)
    {
        var all = predicates.ToList();
        var row = all[0].Parameters[0];
        var any = all.Skip(1).Aggregate(all[0].Body, (matches, predicate) =>
            Expression.OrElse(matches, ReplacingExpressionVisitor.Replace(predicate.Parameters[0], row, predicate.Body)));
        return Expression.Lambda<Func<TEntity, bool>>(any, row);
    }

    /// <summary>Ids a lookup over <see cref="UuidPrefixRanges{TEntity}"/> reads in one statement.</summary>
    public const int IdsPerStatement = 50;

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveUuidLegacyIdsAsync" />
    /// <param name="rows">The table's rows, live or deleted, untracked.</param>
    /// <param name="ids">The ids a pulled copy names records by; any not shaped as a uuid prefix is skipped.</param>
    /// <param name="ct">Stops the reads.</param>
    public static async Task<IEnumerable<WireLegacyId>> ResolveUuidLegacyIdsAsync<TEntity>(
        IQueryable<TEntity> rows, IReadOnlyCollection<string> ids, CancellationToken ct)
        where TEntity : class, ILegacyIdentified
    {
        var prefixes = ids.Where(MongoObjectId.IsGuidPrefixShaped).Distinct(StringComparer.Ordinal).ToList();
        if (prefixes.Count == 0)
            return [];

        var legacyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in prefixes.Chunk(IdsPerStatement))
        {
            legacyIds.UnionWith(await LiveAndDeletedWhere(rows, AnyOf(chunk.SelectMany(UuidPrefixRanges<TEntity>)))
                .Select(e => e.LegacyId!)
                .ToListAsync(ct));
        }

        var wanted = prefixes.ToHashSet(StringComparer.Ordinal);
        return legacyIds
            .Select(legacyId => (Wire: Guid.TryParse(legacyId, out var uuid) ? MongoObjectId.FromGuid(uuid) : null, LegacyId: legacyId))
            .Where(r => r.Wire is not null && wanted.Contains(r.Wire))
            .Select(r => new WireLegacyId(r.Wire!, r.LegacyId))
            .ToList();
    }

    /// <summary>
    /// The rows of <paramref name="rows"/>, live or deleted, that <paramref name="match"/> keeps, read as
    /// a live half and a deleted half. Most record tables' <c>(tenant_id, legacy_id)</c> indexes each
    /// hold only live or only deleted rows (notes and state spans also carry a non-partial <c>_any</c>),
    /// so a read with no <c>deleted_at</c> predicate can probe none of them and walks the tenant.
    /// </summary>
    private static IQueryable<TEntity> LiveAndDeletedWhere<TEntity>(IQueryable<TEntity> rows, Expression<Func<TEntity, bool>> match)
        where TEntity : class, ISoftDeletable =>
        rows.Where(e => e.DeletedAt == null).Where(match)
            .Concat(rows.Where(e => e.DeletedAt != null).Where(match));

    /// <summary>
    /// The hash a treatment's legacy id goes upstream as (<see cref="MongoObjectId.Coerce"/>), or none
    /// for an ObjectId or a uuid, which go as themselves and as their prefix.
    /// </summary>
    public static IEnumerable<string> HashedWireIds(string legacyId) =>
        MongoObjectId.IsObjectId(legacyId) || Guid.TryParse(legacyId, out _) ? [] : [MongoObjectId.Coerce(legacyId)!];

    /// <summary>
    /// The legacy ids among <paramref name="windowLegacyIds"/>, the distinct legacy ids, live or deleted, of the
    /// rows timed within the window, one of whose <paramref name="wiresOf"/> is one of <paramref name="ids"/>.
    /// </summary>
    public static async Task<IEnumerable<WireLegacyId>> ResolveWindowLegacyIdsAsync(
        IQueryable<string> windowLegacyIds, IReadOnlyCollection<string> ids, Func<string, IEnumerable<string>> wiresOf, CancellationToken ct)
    {
        var hashes = ids.Where(MongoObjectId.IsObjectId).ToHashSet(StringComparer.Ordinal);
        if (hashes.Count == 0)
            return [];

        return (await windowLegacyIds.ToListAsync(ct))
            .SelectMany(legacyId => wiresOf(legacyId).Where(hashes.Contains).Select(wire => new WireLegacyId(wire, legacyId)))
            .ToList();
    }

    /// <summary>Bounds the OR chain <see cref="IdInAnyRange{TEntity}"/> builds for one query.</summary>
    public const int OwnIdRangesPerQuery = 200;

    /// <summary>The uuid range each of <paramref name="ids"/> names by <see cref="MongoObjectId.TryGetOwnIdRange"/>.</summary>
    public static List<(string Id, Guid Low, Guid High)> OwnIdRanges(IReadOnlyCollection<string> ids)
    {
        var ranges = new List<(string Id, Guid Low, Guid High)>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (MongoObjectId.TryGetOwnIdRange(id, out var low, out var high))
                ranges.Add((id, low, high));
        }

        return ranges;
    }

    /// <summary>The ids among <paramref name="ranges"/> that name the row <paramref name="id"/>: its uuid and that uuid's prefix may both.</summary>
    public static IEnumerable<string> NamesOf(Guid id, IEnumerable<(string Id, Guid Low, Guid High)> ranges) =>
        ranges.Where(r => id >= r.Low && id <= r.High).Select(r => r.Id);

    /// <summary>Whether a row's own id falls in any of <paramref name="ranges"/>.</summary>
    public static Expression<Func<TEntity, bool>> IdInAnyRange<TEntity>(IEnumerable<(string Id, Guid Low, Guid High)> ranges)
        where TEntity : class, IIdentified
    {
        var row = Expression.Parameter(typeof(TEntity), "e");
        var id = Expression.Property(row, nameof(IIdentified.Id));
        Expression? any = null;
        foreach (var (_, low, high) in ranges)
        {
            // Closure members rather than constants, so EF sends the bounds as parameters.
            Expression<Func<Guid>> lowBound = () => low;
            Expression<Func<Guid>> highBound = () => high;
            var inRange = Expression.AndAlso(
                Expression.GreaterThanOrEqual(id, lowBound.Body),
                Expression.LessThanOrEqual(id, highBound.Body));
            any = any is null ? inRange : Expression.OrElse(any, inRange);
        }

        return Expression.Lambda<Func<TEntity, bool>>(any ?? Expression.Constant(false), row);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveKeyedOwnIdsAsync" />
    /// <param name="rows">The table's rows, live or deleted, untracked.</param>
    /// <param name="ids">The ids a pulled copy names records by: a record's own uuid or its 24-hex prefix.</param>
    /// <param name="ct">Stops the reads.</param>
    public static async Task<IEnumerable<WireLegacyId>> ResolveKeyedOwnIdsAsync<TEntity>(
        IQueryable<TEntity> rows, IReadOnlyCollection<string> ids, CancellationToken ct)
        where TEntity : class, ILegacyIdentified
    {
        var ranges = OwnIdRanges(ids);
        if (ranges.Count == 0)
            return [];

        var resolved = new List<WireLegacyId>();
        foreach (var chunk in ranges.Chunk(OwnIdRangesPerQuery))
        {
            var found = await rows
                .Where(e => e.LegacyId != null)
                .Where(IdInAnyRange<TEntity>(chunk))
                .Select(e => new { e.Id, LegacyId = e.LegacyId! })
                .ToListAsync(ct);
            foreach (var row in found.OrderBy(r => r.Id))
                resolved.AddRange(NamesOf(row.Id, chunk).Select(name => new WireLegacyId(name, row.LegacyId)));
        }

        return resolved;
    }

    /// <summary>A row holding a legacy id, as <see cref="WriteBackMaySend"/> weighs it.</summary>
    public sealed record WriteBackCandidate(
        string LegacyId, Guid Id, string? Source, DateTime? DeletedAt, bool WrittenLive, string? SentFingerprint,
        DateTime? At = null)
    {
        public WriteBackSendable Sendable => new(
            LegacyId, Source, SentFingerprint, DeletedAt == null, At is { } at ? new StoredAt(Id, at) : null);
    }

    /// <summary>
    /// The rule of <see cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync"/>
    /// over <paramref name="rows"/>, the rows that block re-creating their legacy ids.
    /// </summary>
    public static List<WriteBackCandidate> WriteBackMaySend(IEnumerable<WriteBackCandidate> rows, string skippedSource) =>
        rows
            .GroupBy(r => r.LegacyId, StringComparer.Ordinal)
            .Select(g => g
                .OrderBy(r => r.DeletedAt == null ? 0 : 1)
                .ThenByDescending(r => r.DeletedAt)
                .ThenBy(r => r.Id)
                .First())
            .Where(r => MaySend(r.SentFingerprint, r.WrittenLive, r.Source, skippedSource))
            .ToList();

    /// <summary>
    /// Whether a row says write-back may have sent its record: it keeps what was sent, or it keeps nothing,
    /// another uploader wrote it live, and it dates from before that was kept. A row of
    /// <paramref name="skippedSource"/> that keeps nothing was never sent.
    /// </summary>
    public static bool MaySend(string? sentFingerprint, bool writtenLive, string? source, string skippedSource) =>
        sentFingerprint is not null || (writtenLive && source != skippedSource);
}
