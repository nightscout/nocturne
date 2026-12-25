using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.GlookoXt.Mappers;

/// <summary>
///     Turns a Glooko XT glucose number into mg/dL. The wire value carries no unit: it is whatever the patient's
///     account displays, and a wrong one misreads every reading by a factor of eighteen.
/// </summary>
public static class GlookoXtGlucoseUnits
{
    /// <summary>
    ///     No sensor or meter reports as many mmol/L (630 mg/dL), and no sensor as few mg/dL: they stop at 39 or 40.
    /// </summary>
    private const double MmolCeiling = 35;

    /// <summary>
    ///     The unit of <paramref name="records"/>: the one the account states, else the one the values prove. Null
    ///     when neither says, which a run of low fingersticks alone cannot, and when the values prove the account wrong.
    /// </summary>
    public static GlucoseUnit? Resolve(GlucoseUnit? account, IReadOnlyCollection<GlookoXtRecord> records)
    {
        GlucoseUnit? proven = records.Any(r => r.GlycemiaCgm > MmolCeiling || r.Glycemia > MmolCeiling) ? GlucoseUnit.MgDl
            : records.Any(r => r.GlycemiaCgm > 0) ? GlucoseUnit.Mmol
            : null;
        return account is null || proven is null || account == proven ? account ?? proven : null;
    }

    /// <summary>
    ///     <paramref name="value"/> in whole mg/dL. A mmol/L reading was rounded to a tenth on its way in, so the
    ///     tenth of a mg/dL that the multiplication yields is noise.
    /// </summary>
    public static double ToMgdl(double value, GlucoseUnit unit) =>
        Math.Round(unit == GlucoseUnit.Mmol ? value * GlucoseConstants.MgdlPerMmol : value, MidpointRounding.AwayFromZero);

    /// <summary>The unit <paramref name="text"/> names, or null.</summary>
    public static GlucoseUnit? Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "mg/dl" or "mgdl" or "mg" => GlucoseUnit.MgDl,
        "mmol/l" or "mmol" => GlucoseUnit.Mmol,
        _ => null,
    };
}
