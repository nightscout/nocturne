using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Keeps on a carb intake the <c>foodType</c> its food line was made from, so a later edit by the app can tell that line
/// from one a person changed, and one a person removed from one that was never made.
/// </summary>
public static class UploadedFoodLabel
{
    private const string Key = "uploadedFoodType";

    /// <summary>A sent <c>foodType</c> as a line's note holds it, or null when it names nothing.</summary>
    public static string? Read(string? foodType) =>
        string.IsNullOrWhiteSpace(foodType) ? null : ColumnText.Fit(foodType, ColumnLengths.TreatmentFood.Note);

    public static string? Of(CarbIntake carbs) => KeptField.String(carbs.AdditionalProperties, Key);

    public static void Keep(CarbIntake carbs, string? label) =>
        carbs.AdditionalProperties = KeptField.Add(carbs.AdditionalProperties, Key, label);

    /// <summary>The line an upload makes: the label with all the carbs, and no food chosen.</summary>
    public static TreatmentFood LineOf(CarbIntake carbs, string label) => new()
    {
        CarbIntakeId = carbs.Id,
        Portions = 0m,
        Carbs = carbs.Carbs.ToDecimal(),
        TimeOffsetMinutes = 0,
        Note = label,
    };

    /// <summary>Whether <paramref name="line"/> is still the line the upload of <paramref name="carbs"/> made.</summary>
    public static bool IsAsMade(TreatmentFood line, CarbIntake carbs) =>
        line is { IsUnedited: true, FoodId: null, Portions: 0m, TimeOffsetMinutes: 0, Note: { } note }
        && line.Carbs == carbs.Carbs.ToDecimal()
        && (Of(carbs) is not { } made || made == note);
}
