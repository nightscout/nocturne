using System.Reflection;
using Nocturne.API.Models.Requests.V4;

namespace Nocturne.API.Controllers.V4.Base;

/// <summary>Gives the fields an update request names as <see cref="IStatesUnchanged.Unchanged"/> what is stored.</summary>
internal static class UnchangedFields
{
    /// <summary>The names among <paramref name="unchanged"/> that are no field of a <typeparamref name="TRequest"/>.</summary>
    public static IEnumerable<string> UnknownIn<TRequest>(IReadOnlyList<string> unchanged) =>
        unchanged.Where(name => !Fields<TRequest>.ByName.ContainsKey(name ?? ""));

    /// <summary>
    /// Sets each field <paramref name="names"/> names of <paramref name="request"/> to that of <paramref name="stored"/>, the request that
    /// would leave the stored record as it is. Fields of one of <paramref name="together"/> say one thing between them,
    /// so they are kept only when all of them are unchanged.
    /// </summary>
    public static void Keep<TRequest>(
        TRequest request, TRequest stored, IReadOnlyList<string> names, IReadOnlyList<string[]> together)
        where TRequest : class
    {
        var unchanged = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        foreach (var group in together.Where(group => !group.All(unchanged.Contains)))
            unchanged.ExceptWith(group);
        foreach (var name in unchanged)
            Fields<TRequest>.ByName[name].SetValue(request, Fields<TRequest>.ByName[name].GetValue(stored));
    }

    private static class Fields<TRequest>
    {
        public static readonly IReadOnlyDictionary<string, PropertyInfo> ByName =
            typeof(TRequest).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanWrite && p.Name != nameof(IStatesUnchanged.Unchanged))
                .ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
    }
}
