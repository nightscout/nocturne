namespace Nocturne.API.Services.V4;

/// <summary>
/// The carbs of the boluses a write under way names that reads show another source's copy of, by the id each treatment
/// is written under. A client is served the bolus without them, so a document with no carbs does not take them out:
/// they would go with the copy that is shown. Ambient, as a store above the decomposer resolves the ids.
/// </summary>
internal static class HiddenMealCarbsScope
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, IReadOnlyList<Guid>>?> Current = new();

    /// <summary>Names the rows of <paramref name="carbs"/> until the scope is disposed.</summary>
    public static IDisposable Open(IReadOnlyDictionary<string, IReadOnlyList<Guid>> carbs)
    {
        var prior = Current.Value;
        Current.Value = carbs;
        return new Closer(prior);
    }

    /// <summary>The rows of the carbs the bolus of treatment <paramref name="id"/> is served without.</summary>
    public static IReadOnlyList<Guid> Of(string? id) => id is null ? [] : Current.Value?.GetValueOrDefault(id) ?? [];

    private sealed class Closer(IReadOnlyDictionary<string, IReadOnlyList<Guid>>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
