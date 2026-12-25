using System.Text.Json;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>What a stored <see cref="PumpSnapshot"/> keeps of the uploaded <c>pump</c> object beside its columns.</summary>
public static class PumpStoredColumns
{
    /// <summary>The additional property that holds the keys of <c>pump</c> no column holds; <c>pump.extended</c> is stored flat beside it.</summary>
    public const string PumpExtrasKey = "uploaded:pump";

    public const string StatusName = "status";

    /// <summary>
    /// When AAPS last had data from the pump, which it sends as <c>pump.status.timestamp</c>; null for a status with no
    /// such time or no <c>pump.extended</c>, which AAPS always sends. The <c>pump.clock</c> of AAPS is the time of the
    /// upload. Other uploaders put the pump's own time in the clock.
    /// </summary>
    public static DateTime? AapsLastContact(PumpSnapshot pump)
    {
        if (pump.AdditionalProperties is not { } stored
            || stored.Keys.All(key => key == PumpExtrasKey)
            || !stored.TryGetValue(PumpExtrasKey, out var extras)
            || JsonSerializer.SerializeToElement(extras) is not { ValueKind: JsonValueKind.Object } uploaded
            || !uploaded.TryGetProperty(StatusName, out var status) || status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty(ApsStoredColumns.TimestampName, out var time) || time.ValueKind != JsonValueKind.String)
            return null;

        return UploaderTimestamp.ParseUtcDateTime(time.GetString());
    }
}
