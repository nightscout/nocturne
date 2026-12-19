using System.Linq.Expressions;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Where <see cref="PatientDevicePriority"/> reads each key of its order from a device of type
/// <typeparamref name="T"/>, and the one list of keys that both the query and the in-memory order apply.
/// </summary>
public sealed class PatientDevicePriorityKeys<T>
{
    private readonly IReadOnlyList<PriorityKey<T>> _order;

    /// <summary>
    /// <paramref name="ordinalText"/> wraps a text key so a query compares it by code point, as the in-memory
    /// order does; null when the provider already does.
    /// </summary>
    public PatientDevicePriorityKeys(
        Expression<Func<T, int?>> rank,
        Expression<Func<T, DateOnly?>> startDate,
        Expression<Func<T, DateTime>> createdAt,
        Expression<Func<T, string?>> serialNumber,
        Expression<Func<T, string?>> catalogId,
        Expression<Func<T, string?>> model,
        Expression<Func<T, Guid>> id,
        Expression<Func<string, string>>? ordinalText = null)
    {
        _order =
        [
            PriorityKey<T>.NullsLast(rank, descending: false),
            PriorityKey<T>.NullsLast(startDate, descending: true),
            PriorityKey<T>.Plain(createdAt, descending: true, canChange: false),
            PriorityKey<T>.Text(serialNumber, ordinalText),
            PriorityKey<T>.Text(catalogId, ordinalText),
            PriorityKey<T>.Text(model, ordinalText),
            PriorityKey<T>.Plain(id, descending: false, canChange: false),
        ];
    }

    internal IEnumerable<ISort<T>> Sorts => _order.SelectMany(key => key.Sorts);

    /// <summary>
    /// What the order reads of <paramref name="device"/> and an edit can change: compare two snapshots to
    /// learn whether the edit can move the device in the order.
    /// </summary>
    public IReadOnlyList<object?> Snapshot(T device) =>
        [.. _order.Where(key => key.CanChange).Select(key => key.Read(device))];
}

internal interface ISort<T>
{
    IOrderedQueryable<T> Apply(IQueryable<T> source, IOrderedQueryable<T>? ordered);

    IOrderedEnumerable<T> Apply(IEnumerable<T> source, IOrderedEnumerable<T>? ordered);
}

internal sealed class Sort<T, TKey>(Expression<Func<T, TKey>> selector, bool descending, IComparer<TKey>? comparer) : ISort<T>
{
    private readonly Func<T, TKey> _compiled = selector.Compile();

    public IOrderedQueryable<T> Apply(IQueryable<T> source, IOrderedQueryable<T>? ordered) =>
        (ordered, descending) switch
        {
            (null, false) => source.OrderBy(selector),
            (null, true) => source.OrderByDescending(selector),
            (_, false) => ordered!.ThenBy(selector),
            (_, true) => ordered!.ThenByDescending(selector),
        };

    public IOrderedEnumerable<T> Apply(IEnumerable<T> source, IOrderedEnumerable<T>? ordered) =>
        (ordered, descending) switch
        {
            (null, false) => source.OrderBy(_compiled, comparer),
            (null, true) => source.OrderByDescending(_compiled, comparer),
            (_, false) => ordered!.ThenBy(_compiled, comparer),
            (_, true) => ordered!.ThenByDescending(_compiled, comparer),
        };
}

/// <summary>
/// One key of the order: what it reads, the sorts it makes, and whether an edit of the device can change
/// what it reads. A key that can be null sorts its nulls last through a sort of its own, since a database
/// and a list place nulls at opposite ends.
/// </summary>
internal sealed class PriorityKey<T>(Func<T, object?> read, bool canChange, IReadOnlyList<ISort<T>> sorts)
{
    public IReadOnlyList<ISort<T>> Sorts { get; } = sorts;

    public bool CanChange { get; } = canChange;

    public object? Read(T device) => read(device);

    public static PriorityKey<T> NullsLast<TKey>(Expression<Func<T, TKey?>> key, bool descending)
        where TKey : struct
    {
        var read = key.Compile();
        var present = Expression.Lambda<Func<T, bool>>(
            Expression.NotEqual(key.Body, Expression.Constant(null, typeof(TKey?))), key.Parameters);
        return new PriorityKey<T>(
            device => read(device),
            canChange: true,
            [new Sort<T, bool>(present, descending: true, comparer: null), new Sort<T, TKey?>(key, descending, comparer: null)]);
    }

    public static PriorityKey<T> Plain<TKey>(Expression<Func<T, TKey>> key, bool descending, bool canChange)
    {
        var read = key.Compile();
        return new PriorityKey<T>(device => read(device), canChange, [new Sort<T, TKey>(key, descending, comparer: null)]);
    }

    public static PriorityKey<T> Text(Expression<Func<T, string?>> key, Expression<Func<string, string>>? ordinalText)
    {
        var read = key.Compile();
        var orEmpty = Expression.Lambda<Func<T, string>>(
            Expression.Coalesce(key.Body, Expression.Constant(string.Empty)), key.Parameters);
        var sorted = ordinalText is null
            ? orEmpty
            : Expression.Lambda<Func<T, string>>(
                new ParameterReplacer(ordinalText.Parameters[0], orEmpty.Body).Visit(ordinalText.Body), key.Parameters);
        return new PriorityKey<T>(device => read(device), canChange: true, [new Sort<T, string>(sorted, descending: false, StringComparer.Ordinal)]);
    }

    private sealed class ParameterReplacer(ParameterExpression parameter, Expression replacement) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == parameter ? replacement : node;
    }
}

/// <summary>
/// The one order of patient devices: the order the glucose stream obeys and the device list shows. A
/// ranked device leads, lowest rank first; then the newest start, a device with a start date before
/// one without; then the newest record. Devices created together tie on all of those, so a serial
/// number, catalog id and model break the tie, compared by code point, and the id only separates
/// identical rows: a v7 id is random in its low bits and would pick a winner by chance.
/// </summary>
public static class PatientDevicePriority
{
    /// <summary>Keys of a <see cref="PatientDevice"/>.</summary>
    public static readonly PatientDevicePriorityKeys<PatientDevice> Keys = new(
        d => d.Rank,
        d => d.StartDate,
        d => d.CreatedAt,
        d => d.SerialNumber,
        d => d.CatalogId,
        d => d.Model,
        d => d.Id);

    /// <summary><paramref name="devices"/> in priority order, translatable to SQL when it is a query.</summary>
    public static IOrderedQueryable<T> InPriorityOrder<T>(this IQueryable<T> devices, PatientDevicePriorityKeys<T> keys) =>
        keys.Sorts.Aggregate((IOrderedQueryable<T>?)null, (ordered, sort) => sort.Apply(devices, ordered))!;

    /// <summary><paramref name="devices"/> in priority order.</summary>
    public static IEnumerable<PatientDevice> InPriorityOrder(this IEnumerable<PatientDevice> devices) =>
        devices.InPriorityOrder(Keys);

    internal static IOrderedEnumerable<T> InPriorityOrder<T>(this IEnumerable<T> devices, PatientDevicePriorityKeys<T> keys) =>
        keys.Sorts.Aggregate((IOrderedEnumerable<T>?)null, (ordered, sort) => sort.Apply(devices, ordered))!;
}
