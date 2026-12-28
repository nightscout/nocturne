using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// How a table names the upstream document a row was stored from: the document's id, the source
/// that wrote the row, and the row's time. <paramref name="IsLegacyId"/> when the id is a legacy id,
/// matched in each of its <see cref="LegacyIdCase.LookupForms(string)"/>.
/// </summary>
internal sealed record SourcedKey<T>(
    Expression<Func<T, string?>> Key,
    Expression<Func<T, string?>> Source,
    Expression<Func<T, DateTime>> At,
    bool IsLegacyId = false)
{
    /// <summary>The values <see cref="Key"/> is matched against for <paramref name="ids"/>.</summary>
    public string[] Forms(string[] ids) => IsLegacyId ? LegacyIdCase.LookupForms(ids) : ids;

    /// <summary><see cref="Forms(string[])"/>, each with the value at its id's index in <paramref name="values"/>.</summary>
    public (string[] Ids, TValue[] Values) Forms<TValue>(string[] ids, TValue[] values)
    {
        if (!IsLegacyId)
            return (ids, values);

        var pairs = ids.Zip(values).SelectMany(p => LegacyIdCase.LookupForms(p.First).Select(form => (Form: form, Value: p.Second))).ToList();
        return ([.. pairs.Select(p => p.Form)], [.. pairs.Select(p => p.Value)]);
    }
}

/// <summary>
/// Queries over the rows one data source stored under upstream ids, for the tables a legacy treatment
/// (<see cref="DecomposedTreatmentTables"/>), entry (<see cref="DecomposedEntryKeys"/>) or activity
/// (<see cref="DecomposedActivityKeys"/>) decomposes into. A V4 record is keyed by its legacy id
/// unless a <see cref="SourcedKey{T}"/> names another.
/// </summary>
internal static class SourcedLegacyRows
{
    public static SourcedKey<T> Legacy<T>() where T : class, IV4TimeSeriesEntity =>
        new(e => e.LegacyId, e => e.DataSource, e => e.Timestamp, IsLegacyId: true);

    /// <summary>A row keyed by the <c>OriginalId</c> it was stored under, as heart rates and step counts are.</summary>
    public static SourcedKey<T> Original<T>() where T : class, IOriginalIdentified, ISourcedEntity, IObservationTimestamped =>
        new(e => e.OriginalId, e => e.DataSource, e => e.Timestamp);

    public static SourcedKey<StateSpanEntity> Spans { get; } = new(s => s.LegacyId, s => s.Source, s => s.StartTimestamp, IsLegacyId: true);

    public static IQueryable<T> FromSource<T>(this IQueryable<T> rows, string source, string[] legacyIds)
        where T : class, IV4TimeSeriesEntity
        => rows.FromSource(Legacy<T>(), source, legacyIds);

    public static IQueryable<T> FromSource<T>(this IQueryable<T> rows, SourcedKey<T> key, string source, string[] ids)
    {
        var asked = key.Forms(ids);
        return rows.Where(key.Over((_, k, s, _) => s == source && k != null && asked.Contains(k)));
    }

    public static IQueryable<StoredLegacyId> StoredAt<T>(this IQueryable<T> rows)
        where T : class, IV4TimeSeriesEntity
        => rows.StoredAt(Legacy<T>());

    public static IQueryable<StoredLegacyId> StoredAt<T>(this IQueryable<T> rows, SourcedKey<T> key)
        => rows.Select(key.Over((_, k, _, at) => new StoredLegacyId(k!, at)));

    /// <summary>The legacy ids <paramref name="source"/>'s live rows among <paramref name="rows"/> carry, each with its row's time.</summary>
    public static IQueryable<StoredLegacyId> StoredFromSource<T>(this IQueryable<T> rows, string source)
        where T : class, IV4TimeSeriesEntity
        => rows.StoredFromSource(Legacy<T>(), source);

    /// <inheritdoc cref="StoredFromSource{T}(IQueryable{T}, string)"/>
    public static IQueryable<StoredLegacyId> StoredFromSource<T>(this IQueryable<T> rows, SourcedKey<T> key, string source)
        => rows.Where(key.Over((_, k, s, _) => s == source && k != null)).StoredAt(key);

    /// <summary>
    /// The live copies a soft delete of <paramref name="matched"/> with <see cref="DuplicateDelete.EveryCopy"/> takes
    /// beside the rows it matches: every other row of their duplicate groups, but of a group with a live row of
    /// <paramref name="kept"/>, whose copies <see cref="AuditedBulkDeleteExtensions.SparingAsync{T}"/> leaves.
    /// </summary>
    public static async Task<IReadOnlyList<LinkedCopy>> CopiesTakenWithAsync<T>(
        this NocturneDbContext db, IQueryable<T> matched, SourcedKey<T> key, IReadOnlyCollection<Guid> kept, CancellationToken ct)
        where T : class, ISoftDeletable
    {
        if (DuplicateGroupPrimaries.RecordTypeOf<T>() is not { } recordType)
            return [];

        var ids = await matched.Where(e => e.DeletedAt == null).Select(e => EF.Property<Guid>(e, "Id")).ToArrayAsync(ct);
        var links = await DuplicateGroupPrimaries.GroupLinksAsync(db, recordType, ids, ct);
        Guid[] mates = [.. links.Select(l => l.RecordId).Except(ids)];
        if (mates.Length == 0)
            return [];

        var live = (await db.LookUpPlannedForAsync(
                mates.Length,
                token => DuplicateGroupPrimaries.GroupCopies(db.Set<T>()).AsNoTracking()
                    .Where(e => e.DeletedAt == null && mates.Contains(EF.Property<Guid>(e, "Id")))
                    .Select(key.Over((e, k, _, at) => new { Id = EF.Property<Guid>(e, "Id"), LegacyId = k, At = at }))
                    .ToListAsync(token),
                ct))
            .ToDictionary(e => e.Id);
        var spared = links.Where(l => live.ContainsKey(l.RecordId) && kept.Contains(l.RecordId)).Select(l => l.CanonicalId).ToHashSet();
        return
        [
            .. links.Where(l => live.ContainsKey(l.RecordId) && !spared.Contains(l.CanonicalId))
                .Select(l => new LinkedCopy(l.CanonicalId, l.RecordId, live[l.RecordId].LegacyId, live[l.RecordId].At)),
        ];
    }

    public static Task<List<(string LegacyId, string? Fingerprint)>> FingerprintsFromSourceAsync<T>(
        this IQueryable<T> rows, string source, string[] legacyIds, CancellationToken ct)
        where T : class, IV4TimeSeriesEntity, IUpstreamFingerprinted
        => rows.FingerprintsFromSourceAsync(Legacy<T>(), source, legacyIds, ct);

    public static async Task<List<(string LegacyId, string? Fingerprint)>> FingerprintsFromSourceAsync<T>(
        this IQueryable<T> rows, SourcedKey<T> key, string source, string[] ids, CancellationToken ct)
        where T : class, IUpstreamFingerprinted
        => (await rows.AsNoTracking().FromSource(key, source, ids)
                .Select(key.Over((e, k, _, _) => new { Key = k!, e.UpstreamFingerprint }))
                .ToListAsync(ct))
            .Select(e => (e.Key, e.UpstreamFingerprint))
            .ToList();

    /// <summary>
    /// Stamps <paramref name="source"/>'s rows under <paramref name="legacyIds"/> that carry no fingerprint
    /// yet, or <paramref name="carrying"/> when given, each with the fingerprint at its id's index in <paramref name="fingerprints"/>, in one statement.
    /// </summary>
    public static Task StampUnfingerprintedAsync<T>(
        this IQueryable<T> rows, string source, string[] legacyIds, string[] fingerprints, CancellationToken ct,
        string? carrying = null)
        where T : class, IV4TimeSeriesEntity, IUpstreamFingerprinted
        => rows.StampUnfingerprintedAsync(Legacy<T>(), source, legacyIds, fingerprints, ct, carrying);

    /// <inheritdoc cref="StampUnfingerprintedAsync{T}(IQueryable{T}, string, string[], string[], CancellationToken, string?)"/>
    public static Task StampUnfingerprintedAsync<T>(
        this IQueryable<T> rows, SourcedKey<T> key, string source, string[] ids, string[] fingerprints, CancellationToken ct,
        string? carrying = null)
        where T : class, IUpstreamFingerprinted
    {
        var (asked, values) = key.Forms(ids, fingerprints);
        return rows.FromSource(key with { IsLegacyId = false }, source, asked)
            .Where(e => e.UpstreamFingerprint == carrying)
            .ExecuteUpdateAsync(u => u.SetProperty(
                e => e.UpstreamFingerprint, key.Over<T, string?>((_, k, _, _) => values[Array.IndexOf(asked, k!)])), ct);
    }

    /// <summary><paramref name="term"/> over a row, with its key, source and time read through <paramref name="key"/>.</summary>
    private static Expression<Func<T, TResult>> Over<T, TResult>(
        this SourcedKey<T> key, Expression<Func<T, string?, string?, DateTime, TResult>> term)
    {
        var row = term.Parameters[0];
        var body = new ReplacingExpressionVisitor(
            [term.Parameters[1], term.Parameters[2], term.Parameters[3]],
            [Of(key.Key, row), Of(key.Source, row), Of(key.At, row)]).Visit(term.Body);
        return Expression.Lambda<Func<T, TResult>>(body, row);
    }

    private static Expression Of<T, TValue>(Expression<Func<T, TValue>> selector, ParameterExpression row) =>
        ReplacingExpressionVisitor.Replace(selector.Parameters[0], row, selector.Body);
}
