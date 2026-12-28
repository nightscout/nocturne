using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Marks a <see cref="BolusCalculation"/> whose upload stated carbs and stored no carb intake for them, so the
/// calculation is the only record of them. A person who deletes the carbs a wizard was uploaded with takes them from its
/// calculation too, but not carbs a later write gives the calculation itself.
/// </summary>
public static class CalculationCarbs
{
    private const string Field = "carbsOfItsOwn";

    public static void Mark(BolusCalculation calculation) =>
        calculation.AdditionalProperties = KeptField.Add(calculation.AdditionalProperties, Field, true);

    public static bool AreItsOwn(BolusCalculation calculation) =>
        KeptField.Bool(calculation.AdditionalProperties, Field) is true;
}
