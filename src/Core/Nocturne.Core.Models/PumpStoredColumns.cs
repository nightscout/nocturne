using System.Text.Json;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>What a stored <see cref="PumpSnapshot"/> keeps of the uploaded <c>pump</c> object beside its columns.</summary>
public static class PumpStoredColumns
{
    /// <summary>The additional property that holds the keys of <c>pump</c> no column holds; <c>pump.extended</c> is stored flat beside it.</summary>
    public const string PumpExtrasKey = "uploaded:pump";

    public const string StatusName = "status";

    /// <summary>The key of <c>pump.extended</c> with the scheduled rate the pump had at the status, in U/h.</summary>
    public const string BaseBasalRateName = "BaseBasalRate";

    private const string ActiveProfileKey = "ActiveProfile";

    /// <summary>
    /// When AAPS last had data from the pump, which it sends as <c>pump.status.timestamp</c>; null for a status with no
    /// such time or no <c>pump.extended</c>, which AAPS always sends. The <c>pump.clock</c> of AAPS is the time of the
    /// upload. Other uploaders put the pump's own time in the clock.
    /// </summary>
    public static DateTime? AapsLastContact(PumpSnapshot pump) => AapsLastContact(pump.AdditionalProperties);

    /// <summary>What the pump status with these additional properties says of the pump, when AAPS sent it.</summary>
    public static AapsPumpReport AapsReportOf(Dictionary<string, object?>? additionalProperties) =>
        new(ScheduledBasalRate(additionalProperties), ActiveProfileName(additionalProperties), AapsLastContact(additionalProperties));

    private static double? ScheduledBasalRate(Dictionary<string, object?>? stored) =>
        Extended(stored, BaseBasalRateName) is { ValueKind: JsonValueKind.Number } sent
        && sent.TryGetDouble(out var rate) && rate > 0 && double.IsFinite(rate)
            ? rate
            : null;

    private static string? ActiveProfileName(Dictionary<string, object?>? stored) =>
        Extended(stored, ActiveProfileKey) is { ValueKind: JsonValueKind.String } sent
        && sent.GetString() is { Length: > 0 } name
            ? ColumnText.Fit(name, ColumnLengths.PumpSnapshot.ActiveProfileName)
            : null;

    private static JsonElement? Extended(Dictionary<string, object?>? stored, string name) =>
        stored is not null && stored.TryGetValue(name, out var value) ? JsonSerializer.SerializeToElement(value) : null;

    private static DateTime? AapsLastContact(Dictionary<string, object?>? additionalProperties)
    {
        if (additionalProperties is not { } stored
            || stored.Keys.All(key => key == PumpExtrasKey)
            || !stored.TryGetValue(PumpExtrasKey, out var extras)
            || JsonSerializer.SerializeToElement(extras) is not { ValueKind: JsonValueKind.Object } uploaded
            || !uploaded.TryGetProperty(StatusName, out var status) || status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty(ApsStoredColumns.TimestampName, out var time) || time.ValueKind != JsonValueKind.String)
            return null;

        return UploaderTimestamp.ParseUtcDateTime(time.GetString());
    }
}

/// <summary>What AAPS says of its pump in a status; each is null when it was not sent or cannot be read.</summary>
/// <param name="ScheduledBasalRate">
/// The scheduled rate the pump had, in U/h. A rate of 0 is unknown: a pump driver of AAPS sends it with no pod active or
/// no connection.
/// </param>
/// <param name="ActiveProfileName">The name of the active profile as sent, with any suffix AAPS added.</param>
/// <param name="LastContactAt"><see cref="PumpStoredColumns.AapsLastContact(PumpSnapshot)"/>.</param>
public readonly record struct AapsPumpReport(double? ScheduledBasalRate, string? ActiveProfileName, DateTime? LastContactAt);
