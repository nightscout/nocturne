using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The stored carbs that the treatments of a write under way name by the id of their record, by the id each treatment
/// is written under. They hold the legacy id of a bolus they were sent with, and a client that holds them apart from it
/// does not name it: the write reaches their row, and nothing else under that legacy id. They keep the legacy id, by
/// which their source sends the meal again. Ambient, as a store above the decomposer resolves the ids.
/// </summary>
internal static class MealCarbsApartScope
{
    private static readonly AsyncLocal<IReadOnlyDictionary<string, CarbIntake>?> Current = new();

    /// <summary>Names <paramref name="carbs"/> until the scope is disposed.</summary>
    public static IDisposable Open(IReadOnlyDictionary<string, CarbIntake> carbs)
    {
        var prior = Current.Value;
        Current.Value = carbs;
        return new Closer(prior);
    }

    /// <summary>The carbs the treatment <paramref name="id"/> names, or <c>null</c>.</summary>
    public static CarbIntake? Of(string? id) => id is null ? null : Current.Value?.GetValueOrDefault(id);

    /// <summary>Whether a treatment of the write names the carbs of row <paramref name="id"/>.</summary>
    public static bool Holds(Guid id) => Current.Value?.Values.Any(c => c.Id == id) == true;

    private sealed class Closer(IReadOnlyDictionary<string, CarbIntake>? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
