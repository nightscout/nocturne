using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The carbs of the boluses a write under way names that reads show another source's copy of, by the id each treatment
/// is written under. A client is served the bolus without them, so a document with no carbs does not take them out:
/// they would go with the copy that is shown. Ambient, as a store above the decomposer resolves the ids.
/// </summary>
internal static class HiddenMealCarbsScope
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, IReadOnlyList<CarbIntake>>?> Current = new();

    /// <summary>
    /// Names <paramref name="carbs"/> until the scope is disposed, beside those of a scope it is opened in: an edit can
    /// write through a create, which resolves the key again.
    /// </summary>
    public static IDisposable Open(IReadOnlyDictionary<string, IReadOnlyList<CarbIntake>> carbs)
    {
        var prior = Current.Value;
        Current.Value = prior is null
            ? carbs
            : carbs.Concat(prior.Where(p => !carbs.ContainsKey(p.Key))).ToDictionary(StringComparer.Ordinal);
        return new Closer(prior);
    }

    /// <summary>The carbs the bolus of treatment <paramref name="id"/> is served without.</summary>
    public static IReadOnlyList<CarbIntake> Of(string? id) => id is null ? [] : Current.Value?.GetValueOrDefault(id) ?? [];

    /// <summary>Whether one of them holds <paramref name="id"/> itself, so a write under it would reach them.</summary>
    public static bool HoldsKey(string? id) => Of(id).Any(c => c.LegacyId == id);

    private sealed class Closer(IReadOnlyDictionary<string, IReadOnlyList<CarbIntake>>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
