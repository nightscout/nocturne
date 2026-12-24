using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Carries the spelling a BG Check's <c>units</c> was uploaded with onto its record, so it is served back as
/// Nightscout stores it: NightscoutKit reads only <c>mg/dL</c> and <c>mmol/L</c> and drops a check with any other,
/// while other clients send <c>mg/dl</c> and <c>mmol</c>.
/// </summary>
public static class UploadedGlucoseUnits
{
    public const string Field = "units";

    public static Dictionary<string, object?>? AddTo(Dictionary<string, object?>? record, Treatment treatment) =>
        KeptField.Add(record, Field, GlucoseUnits.Parse(treatment.Units) is null ? null : treatment.Units);

    /// <summary>The uploaded spelling while the check is still in that unit, else Nightscout's own.</summary>
    public static string Of(BGCheck bgCheck) =>
        KeptField.String(bgCheck.AdditionalProperties, Field) is { } sent && GlucoseUnits.Parse(sent) == (bgCheck.Units ?? GlucoseUnit.MgDl)
            ? sent
            : bgCheck.Units == GlucoseUnit.Mmol ? "mmol" : "mg/dl";
}
