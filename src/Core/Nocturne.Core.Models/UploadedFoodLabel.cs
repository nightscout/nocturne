using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Keeps on a carb intake the <c>foodType</c> its food line is made from, so a later edit by the app can tell that line
/// from one a person changed. The line is written after the carbs, and a write that fails between the two leaves none, so
/// that a person removed it is kept apart (<see cref="IsRemoved"/>): only then does the app's next upload not make it.
/// </summary>
public static class UploadedFoodLabel
{
    public const string Key = "uploadedFoodType";

    public const string RemovedKey = "uploadedFoodRemoved";

    /// <summary>A sent <c>foodType</c> as a line's note holds it, or null when it names nothing.</summary>
    public static string? Read(string? foodType) =>
        string.IsNullOrWhiteSpace(foodType) ? null : ColumnText.Fit(foodType, ColumnLengths.TreatmentFood.Note);

    public static string? Of(CarbIntake carbs) => KeptField.String(carbs.AdditionalProperties, Key);

    public static void Keep(CarbIntake carbs, string? label) =>
        carbs.AdditionalProperties = KeptField.Add(carbs.AdditionalProperties, Key, label);

    /// <summary>Whether a person removed the last food line of <paramref name="carbs"/>.</summary>
    public static bool IsRemoved(CarbIntake carbs) => KeptField.Bool(carbs.AdditionalProperties, RemovedKey) == true;

    public static void KeepRemoved(CarbIntake carbs) =>
        carbs.AdditionalProperties = KeptField.Add(carbs.AdditionalProperties, RemovedKey, true);

    /// <summary>The line an upload makes: the label with all the carbs, and no food chosen.</summary>
    public static TreatmentFood LineOf(CarbIntake carbs, string label) => new()
    {
        CarbIntakeId = carbs.Id,
        Portions = 0m,
        Carbs = carbs.Carbs.ToDecimal(),
        TimeOffsetMinutes = 0,
        Note = label,
    };

    /// <summary>
    /// Whether <paramref name="line"/> is the one the upload of <paramref name="carbs"/> made, and nobody changed it. Where
    /// no label was kept, the upload had none and the line is a person's, or both are from before it was kept, when the
    /// upload stored its line right after the carbs. Carbs entered in Nocturne have no uploader's id, but for the one an
    /// app's edit gives them, a form of their own.
    /// </summary>
    public static bool IsTheUploads(TreatmentFood line, CarbIntake carbs) =>
        line is { IsUnedited: true, CarbsUnknown: false, FoodId: null, Portions: 0m, TimeOffsetMinutes: 0, Note: { } note }
        && (Of(carbs) is { } made
            ? made == note
            : carbs.LegacyId is { } key && key != carbs.Id.ToString() && key != MongoObjectId.FromGuid(carbs.Id)
                && line.CreatedAt - carbs.CreatedAt is var after && after >= TimeSpan.Zero && after < MadeWithin
                && line.Carbs == carbs.Carbs.ToDecimal());

    private static readonly TimeSpan MadeWithin = TimeSpan.FromSeconds(5);
}
