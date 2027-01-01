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

    /// <summary>
    /// Kept with the label from the write of the carbs until that of their line, which follows it and commits on its own.
    /// Without it, carbs whose line was never written look as those whose line a person removed. It holds the note of the
    /// line that is to be replaced, empty when there is none.
    /// </summary>
    public const string PendingKey = "uploadedFoodPending";

    /// <summary>A sent <c>foodType</c> as a line's note holds it, or null when it names nothing.</summary>
    public static string? Read(string? foodType) =>
        string.IsNullOrWhiteSpace(foodType) ? null : ColumnText.Fit(foodType, ColumnLengths.TreatmentFood.Note);

    public static string? Of(CarbIntake carbs) => KeptField.String(carbs.AdditionalProperties, Key);

    public static void Keep(CarbIntake carbs, string? label) =>
        carbs.AdditionalProperties = KeptField.Add(carbs.AdditionalProperties, Key, label);

    /// <summary>Whether the line of the label <paramref name="carbs"/> keep is still to be written.</summary>
    public static bool IsPending(CarbIntake carbs) => Replaced(carbs) is not null;

    private static string? Replaced(CarbIntake carbs) => KeptField.String(carbs.AdditionalProperties, PendingKey);

    public static void KeepPending(CarbIntake carbs, string? replaced) =>
        carbs.AdditionalProperties = KeptField.Add(carbs.AdditionalProperties, PendingKey, replaced ?? "");

    public static void Settle(CarbIntake carbs) => carbs.AdditionalProperties?.Remove(PendingKey);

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
            ? made == note || Replaced(carbs) == note
            : carbs.LegacyId is { } key && key != carbs.Id.ToString() && key != MongoObjectId.FromGuid(carbs.Id)
                && line.CreatedAt - carbs.CreatedAt is var after && after >= TimeSpan.Zero && after < MadeWithin
                && line.Carbs == carbs.Carbs.OrUnknown(ValueLimits.Grams)?.ToDecimal());

    private static readonly TimeSpan MadeWithin = TimeSpan.FromSeconds(5);
}
