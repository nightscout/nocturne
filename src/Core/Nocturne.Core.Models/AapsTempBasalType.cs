using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// The <c>type</c> AAPS sends on a temp basal, read as the <see cref="TempBasalOrigin"/> it implies.
/// <c>NORMAL</c> and a type AAPS does not send imply none.
/// </summary>
public static class AapsTempBasalType
{
    public static TempBasalOrigin? OriginOf(string? type) => type switch
    {
        "PUMP_SUSPEND" or "EMULATED_PUMP_SUSPEND" => TempBasalOrigin.Suspended,
        "FAKE_EXTENDED" => TempBasalOrigin.ExtendedBolus,
        "SUPERBOLUS" => TempBasalOrigin.Superbolus,
        _ => null,
    };
}
