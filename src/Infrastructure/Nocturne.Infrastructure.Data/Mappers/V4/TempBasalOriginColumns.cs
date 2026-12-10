using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Infrastructure.Data.Mappers.V4;

/// <summary>
/// Reads the stored <c>origin</c> and <c>origin_evidence</c> strings of a temp basal. Only a defined
/// member name reads as a value, so a stored number or an unknown name reads as the fallback.
/// </summary>
internal static class TempBasalOriginColumns
{
    public static TempBasalOrigin OriginOf(string? stored) =>
        EnumNames.TryParseDefined<TempBasalOrigin>(stored, out var origin) ? origin : TempBasalOrigin.Inferred;

    public static TempBasalOriginEvidence? EvidenceOf(string? stored) =>
        EnumNames.TryParseDefined<TempBasalOriginEvidence>(stored, out var evidence) ? evidence : null;
}
