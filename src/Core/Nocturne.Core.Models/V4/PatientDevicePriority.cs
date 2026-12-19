using System.Linq.Expressions;

namespace Nocturne.Core.Models.V4;

/// <summary>Where <see cref="PatientDevicePriority"/> reads each key of its order from a device of type <typeparamref name="T"/>.</summary>
public sealed record PatientDevicePriorityKeys<T>(
    Expression<Func<T, int?>> Rank,
    Expression<Func<T, DateOnly?>> StartDate,
    Expression<Func<T, DateTime>> CreatedAt,
    Expression<Func<T, string?>> SerialNumber,
    Expression<Func<T, string?>> CatalogId,
    Expression<Func<T, string>> Model,
    Expression<Func<T, Guid>> Id);

/// <summary>
/// The one order of patient devices: the order the glucose stream obeys and the device list shows. A
/// ranked device leads, lowest rank first; then the newest start, a device with a start date before
/// one without; then the newest record. Devices created together tie on all of those, so a serial
/// number, catalog id and model break the tie, and the id only separates identical rows: a v7 id is
/// random in its low bits and would pick a winner by chance.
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
        devices
            .OrderBy(IsNull(keys.Rank))
            .ThenBy(keys.Rank)
            .ThenByDescending(IsNotNull(keys.StartDate))
            .ThenByDescending(keys.StartDate)
            .ThenByDescending(keys.CreatedAt)
            .ThenBy(OrEmpty(keys.SerialNumber))
            .ThenBy(OrEmpty(keys.CatalogId))
            .ThenBy(keys.Model)
            .ThenBy(keys.Id);

    /// <summary><paramref name="devices"/> in priority order.</summary>
    public static IEnumerable<PatientDevice> InPriorityOrder(this IEnumerable<PatientDevice> devices) =>
        devices.AsQueryable().InPriorityOrder(Keys).AsEnumerable();

    private static Expression<Func<T, bool>> IsNull<T, TKey>(Expression<Func<T, TKey?>> key) where TKey : struct =>
        Expression.Lambda<Func<T, bool>>(
            Expression.Equal(key.Body, Expression.Constant(null, typeof(TKey?))), key.Parameters);

    private static Expression<Func<T, bool>> IsNotNull<T, TKey>(Expression<Func<T, TKey?>> key) where TKey : struct =>
        Expression.Lambda<Func<T, bool>>(
            Expression.NotEqual(key.Body, Expression.Constant(null, typeof(TKey?))), key.Parameters);

    private static Expression<Func<T, string>> OrEmpty<T>(Expression<Func<T, string?>> key) =>
        Expression.Lambda<Func<T, string>>(
            Expression.Coalesce(key.Body, Expression.Constant(string.Empty)), key.Parameters);
}
