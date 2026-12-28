using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// Reads meal events: carb intakes grouped with the boluses sharing their correlation identifier.
/// </summary>
/// <seealso cref="MealEvent"/>
public interface IMealReadService
{
    /// <summary>
    /// The meal events whose carb intakes fall in [<paramref name="from"/>, <paramref name="to"/>], newest
    /// first. An intake with no correlation identifier is an event of its own. In demo mode or a demo
    /// tenant only demo records are returned, and otherwise demo records are left out. When
    /// <paramref name="attributed"/> is set, only events whose <see cref="MealEvent.IsAttributed"/> matches are returned.
    /// </summary>
    Task<IReadOnlyList<MealEvent>> GetMealsAsync(
        DateTime from,
        DateTime to,
        bool? attributed,
        CancellationToken ct = default
    );
}
