using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The one predicate for "the rows a data source produced".
/// </summary>
/// <remarks>
/// A row carries two independent handles on its origin (<see cref="ISourcedEntity"/>), and
/// data-source discovery surfaces a list entry under whichever handle it found: glucose and APS
/// discovery group by <c>Device</c>, the non-glucose aggregate groups by <c>DataSource</c>. A
/// caller holding one such identifier therefore cannot know which handle it names, so a lookup or
/// purge has to match either. Matching <c>DataSource</c> alone misses a rig surfaced from APS
/// discovery (its snapshots carry the importing connector's id); requiring <c>DataSource</c> to be
/// null before falling back to <c>Device</c> misses the same rows.
/// </remarks>
public static class SourceFilter
{
    /// <summary>
    /// <paramref name="source"/> as the <c>Device</c> column of <typeparamref name="TEntity"/> holds it. The
    /// column is cut on save and its length differs per table. <c>DataSource</c> is an identity and is never cut.
    /// </summary>
    internal static string StoredDevice<TEntity>(string source) =>
        ColumnText.Fit(source, DeviceColumn<TEntity>.Length);

    private static class DeviceColumn<TEntity>
    {
        public static readonly int Length =
            typeof(TEntity).GetProperty(nameof(ISourcedEntity.Device))?.GetCustomAttribute<MaxLengthAttribute>()?.Length
            ?? int.MaxValue;
    }

    /// <summary>
    /// Rows whose <c>DataSource</c> is <paramref name="source"/>, or whose <c>Device</c> is as
    /// <see cref="StoredDevice{TEntity}"/> cuts it.
    /// </summary>
    public static Expression<Func<TEntity, bool>> For<TEntity>(string source)
        where TEntity : ISourcedEntity
    {
        var device = StoredDevice<TEntity>(source);
        return e => e.DataSource == source || e.Device == device;
    }

    /// <summary>
    /// The rows of <see cref="For{TEntity}(string)"/> as disjoint parts, each one range of an index: the rows
    /// whose <c>DataSource</c> is <paramref name="source"/>, then those only their <c>Device</c> names,
    /// split by where their <c>DataSource</c> sorts.
    /// </summary>
    /// <remarks>
    /// A read of a source's rows unions these. The planner sizes the <c>DataSource OR Device</c> test
    /// from the whole table's statistics, not the tenant's, so a source that is common across the
    /// instance and absent from the tenant reads the tenant's every row. Each part here is an equality on
    /// <c>(tenant_id, data_source)</c> or a range of <c>(tenant_id, device, data_source)</c>, so a source
    /// the tenant holds none of reads nothing. The <c>Device</c> parts compare <c>DataSource</c> with
    /// <c>&lt;</c> and <c>&gt;</c> rather than <c>&lt;&gt;</c> because only a range bounds an index scan, and
    /// test it for null because <see cref="string.Compare(string, string)"/> orders null first where SQL
    /// compares it as unknown.
    /// </remarks>
    public static IReadOnlyList<Expression<Func<TEntity, bool>>> Parts<TEntity>(string source)
        where TEntity : ISourcedEntity
    {
        var device = StoredDevice<TEntity>(source);
        return
        [
            e => e.DataSource == source,
            e => e.Device == device && e.DataSource == null,
            e => e.Device == device && e.DataSource != null && string.Compare(e.DataSource, source) < 0,
            e => e.Device == device && e.DataSource != null && string.Compare(e.DataSource, source) > 0,
        ];
    }

    /// <summary>
    /// The rows whose <c>DataSource ?? Device</c> is <paramref name="key"/>, which is how the connections list
    /// groups the rows no credential wrote.
    /// </summary>
    public static Expression<Func<TEntity, bool>> KeyedBy<TEntity>(string key)
        where TEntity : ISourcedEntity
    {
        var device = StoredDevice<TEntity>(key);
        return e => e.DataSource == key || (e.DataSource == null && e.Device == device);
    }

    /// <summary>
    /// Rows one of <paramref name="grantIds"/> inserted.
    /// </summary>
    public static Expression<Func<TEntity, bool>> WrittenBy<TEntity>(IReadOnlyList<Guid> grantIds)
        where TEntity : IWriterStamped
        => e => e.WriterGrantId != null && grantIds.Contains(e.WriterGrantId.Value);

    /// <summary>
    /// The rows <paramref name="selector"/> names, with <paramref name="source"/> as the predicate of a
    /// source: one test on the row, for a query correlated with another row.
    /// </summary>
    public static Expression<Func<TEntity, bool>> For<TEntity>(
        RecordSelector selector, Func<string, Expression<Func<TEntity, bool>>> source)
        where TEntity : IWriterStamped
        => selector switch
        {
            RecordSelector.BySource s => And(source(s.Source), InPart<TEntity>(s.Part)),
            RecordSelector.ByWriters w => WrittenBy<TEntity>(w.GrantIds),
            _ => throw new ArgumentOutOfRangeException(nameof(selector), selector, null),
        };

    /// <summary>The rows <paramref name="selector"/> names, by <see cref="For{TEntity}(string)"/> or <see cref="WrittenBy{TEntity}"/>.</summary>
    public static Expression<Func<TEntity, bool>> Named<TEntity>(RecordSelector selector)
        where TEntity : ISourcedEntity, IWriterStamped
        => For<TEntity>(selector, For<TEntity>);

    /// <summary>The rows <see cref="Named{TEntity}"/> leaves out.</summary>
    public static Expression<Func<TEntity, bool>> NotNamed<TEntity>(RecordSelector selector)
        where TEntity : ISourcedEntity, IWriterStamped
        => Not(Named<TEntity>(selector));

    /// <summary>The rows of <typeparamref name="TEntity"/> in <paramref name="part"/>, or null when it is the whole source.</summary>
    private static Expression<Func<TEntity, bool>>? InPart<TEntity>(SourcePart? part)
        where TEntity : IWriterStamped
    {
        if (part is null)
            return null;
        if (V4RecordTables.ModelOf(typeof(TEntity)) is not { } model || !part.Kinds.TryGetValue(model, out var kept))
            return _ => false;

        Expression<Func<TEntity, bool>> inPart = _ => true;
        if (part.From is { } from)
        {
            if (V4RecordTables.MillsNameOf(typeof(TEntity)) is { } mills)
            {
                var fromMills = new DateTimeOffset(from, TimeSpan.Zero).ToUnixTimeMilliseconds();
                inPart = And(inPart, e => EF.Property<long>(e, mills) >= fromMills);
            }
            else
            {
                var time = V4RecordTables.EventTimeNameOf(typeof(TEntity));
                inPart = And(inPart, e => EF.Property<DateTime>(e, time) >= from);
            }
        }

        if (kept.WithoutSyncIdentifier)
            inPart = And(inPart, e => EF.Property<string?>(e, nameof(ISyncDedupable.SyncIdentifier)) != null);
        var id = RecordIdNameOf<TEntity>();
        if (kept.Ids.Count > 0)
        {
            string[] ids = [.. kept.Ids];
            inPart = And(inPart, e => EF.Property<string?>(e, id) == null || !ids.Contains(EF.Property<string>(e, id)));
        }

        if (kept.Only.Count > 0)
            inPart = And(inPart, kept.Only
                .Select(prefix => (Expression<Func<TEntity, bool>>)(e => EF.Property<string>(e, id).StartsWith(prefix)))
                .Aggregate(Or));

        foreach (var name in IdNames<TEntity>.All)
            foreach (var prefix in kept.Prefixes)
                inPart = And(inPart, e => EF.Property<string?>(e, name) == null || !EF.Property<string>(e, name).StartsWith(prefix));
        return inPart;
    }

    /// <summary>The property that holds the id its source stored a row of <typeparamref name="TEntity"/> under.</summary>
    internal static string RecordIdNameOf<TEntity>() =>
        typeof(IOriginalIdentified).IsAssignableFrom(typeof(TEntity))
            ? nameof(IOriginalIdentified.OriginalId)
            : nameof(ILegacyIdentified.LegacyId);

    /// <summary>The columns that hold the id a source stored a row under.</summary>
    private static class IdNames<TEntity>
    {
        public static readonly string[] All =
        [
            .. new[] { RecordIdNameOf<TEntity>(), nameof(ISyncDedupable.SyncIdentifier) }
                .Where(name => typeof(TEntity).GetProperty(name) is not null),
        ];
    }

    private static Expression<Func<TEntity, bool>> And<TEntity>(
        Expression<Func<TEntity, bool>> one, Expression<Func<TEntity, bool>>? other)
        => other is null
            ? one
            : Expression.Lambda<Func<TEntity, bool>>(
                Expression.AndAlso(one.Body, new Rebind(other.Parameters[0], one.Parameters[0]).Visit(other.Body)), one.Parameters);

    private static Expression<Func<TEntity, bool>> Or<TEntity>(
        Expression<Func<TEntity, bool>> one, Expression<Func<TEntity, bool>> other)
        => Expression.Lambda<Func<TEntity, bool>>(
            Expression.OrElse(one.Body, new Rebind(other.Parameters[0], one.Parameters[0]).Visit(other.Body)), one.Parameters);

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : node;
    }

    /// <summary>The rows <paramref name="predicate"/> leaves out.</summary>
    public static Expression<Func<TEntity, bool>> Not<TEntity>(Expression<Func<TEntity, bool>> predicate)
        => Expression.Lambda<Func<TEntity, bool>>(Expression.Not(predicate.Body), predicate.Parameters);

    /// <summary>
    /// The rows of <paramref name="rows"/> that <paramref name="selector"/> names: a source's as the
    /// union of its <paramref name="sourceParts"/>, so each part is read off its own index as a read of
    /// <see cref="Parts{TEntity}"/> is, and a set of writers' by <see cref="WrittenBy{TEntity}"/>.
    /// </summary>
    public static IQueryable<TEntity> Selected<TEntity>(
        this IQueryable<TEntity> rows,
        RecordSelector selector,
        Func<string, IReadOnlyList<Expression<Func<TEntity, bool>>>> sourceParts)
        where TEntity : IWriterStamped
        => selector switch
        {
            RecordSelector.BySource s => sourceParts(s.Source)
                .Select(part => rows.Where(And(part, InPart<TEntity>(s.Part))))
                .Aggregate(Queryable.Concat),
            RecordSelector.ByWriters w => rows.Where(WrittenBy<TEntity>(w.GrantIds)),
            _ => throw new ArgumentOutOfRangeException(nameof(selector), selector, null),
        };

    /// <summary>Applies <see cref="Selected{TEntity}(IQueryable{TEntity}, RecordSelector, Func{string, IReadOnlyList{Expression{Func{TEntity, bool}}}})"/> with <see cref="Parts{TEntity}"/>.</summary>
    public static IQueryable<TEntity> Selected<TEntity>(this IQueryable<TEntity> rows, RecordSelector selector)
        where TEntity : ISourcedEntity, IWriterStamped
        => rows.Selected(selector, Parts<TEntity>);
}
