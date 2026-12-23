namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     A bolus of the same meal as a carb entry, whose own carbs can be those of the entry: the source repeats them on
///     the bolus, or an earlier release stored the entry under the id of the bolus.
/// </summary>
/// <param name="LegacyId">The legacy id of the bolus, which its own carbs are stored under too.</param>
/// <param name="NamesCarbs">Whether the source gives the bolus carbs, which then stand for the entry whatever their amount.</param>
public sealed record MealBolus(string LegacyId, bool NamesCarbs);
