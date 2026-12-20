using System.Linq.Expressions;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Where <see cref="PatientDevicePriority"/> reads each key of its order from a device of type
/// <typeparamref name="T"/>, and the one list of keys that both the query and the in-memory order apply.
/// </summary>
public sealed class PatientDevicePriorityKeys<T>
{
    private readonly IReadOnlyList<PriorityKey<T>> _order;

    /// <summary>Reads each key of the order through its expression.</summary>
    public PatientDevicePriorityKeys(
        Expression<Func<T, int?>> rank,
        Expression<Func<T, DateOnly?>> startDate,
        Expression<Func<T, DateTime>> createdAt,
        Expression<Func<T, Guid>> id)
    {
        _order =
        [
            PriorityKey<T>.NullsLast(rank, descending: false),
            PriorityKey<T>.NullsLast(startDate, descending: true),
            PriorityKey<T>.Plain(createdAt, descending: true, canChange: false),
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

internal sealed class Sort<T, TKey>(Expression<Func<T, TKey>> selector, bool descending) : ISort<T>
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
            (null, false) => source.OrderBy(_compiled),
            (null, true) => source.OrderByDescending(_compiled),
            (_, false) => ordered!.ThenBy(_compiled),
            (_, true) => ordered!.ThenByDescending(_compiled),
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
            [new Sort<T, bool>(present, descending: true), new Sort<T, TKey?>(key, descending)]);
    }

    public static PriorityKey<T> Plain<TKey>(Expression<Func<T, TKey>> key, bool descending, bool canChange)
    {
        var read = key.Compile();
        return new PriorityKey<T>(device => read(device), canChange, [new Sort<T, TKey>(key, descending)]);
    }
}

/// <summary>
/// The one order of patient devices: the order the glucose stream obeys and the device list shows. A
/// ranked device leads, lowest rank first; then the newest start, a device with a start date before
/// one without; then the newest record; then the lower id. Devices created together tie on all but the
/// id, so the id decides between them: in the order they were created (<see cref="PatientDeviceIds"/>),
/// or, for ids minted before that, in an order that never changes once stored. No key may be added
/// before the id, or a stored tie would move a tenant's glucose history to another CGM.
/// </summary>
public static class PatientDevicePriority
{
    /// <summary>Keys of a <see cref="PatientDevice"/>.</summary>
    public static readonly PatientDevicePriorityKeys<PatientDevice> Keys = new(
        d => d.Rank,
        d => d.StartDate,
        d => d.CreatedAt,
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
