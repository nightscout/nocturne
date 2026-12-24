using System.Text.Json;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// The <c>icfg</c> AAPS sends with a bolus and a profile switch: the insulin that a follower works out its insulin on
/// board with. It is served from the insulin the record holds, so it follows an edit of that insulin.
/// </summary>
/// <remarks>
/// NIGHTSCOUT-COMPAT: Nightscout serves the object it was sent. The record holds its action time to a tenth of an hour
/// and its peak to a minute, so those are what is served.
/// </remarks>
public static class AapsInsulin
{
    public const string Field = "icfg";

    private const string Label = "insulinLabel";
    private const string EndTime = "insulinEndTime";
    private const string PeakTime = "insulinPeakTime";
    private const string Concentration = "concentration";

    private const double MillisPerHour = 3_600_000;
    private const long MillisPerMinute = 60_000;

    /// <summary>The insulin <paramref name="treatment"/> was sent with, linked to none of the person's; null when it names no action time.</summary>
    public static TreatmentInsulinContext? Read(Treatment treatment)
    {
        if (treatment.AdditionalProperties?.GetValueOrDefault(Field) is not JsonElement { ValueKind: JsonValueKind.Object } icfg)
            return null;

        try
        {
            var end = icfg.TryGetProperty(EndTime, out var sentEnd) ? sentEnd.GetInt64() : 0;
            var peak = icfg.TryGetProperty(PeakTime, out var sentPeak) ? sentPeak.GetInt64() : 0;
            if (end <= 0 || peak <= 0)
                return null;

            return new TreatmentInsulinContext
            {
                PatientInsulinId = Guid.Empty,
                InsulinName = icfg.TryGetProperty(Label, out var label) ? label.GetString() ?? "" : "",
                Dia = ScaledRounding.Round(end / MillisPerHour, 1),
                Peak = (int)(peak / MillisPerMinute),
                Concentration = icfg.TryGetProperty(Concentration, out var ratio) && ratio.ValueKind == JsonValueKind.Number
                    ? (int)Math.Round(ratio.GetDouble() * 100)
                    : null,
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Serves <paramref name="insulin"/> on <paramref name="treatment"/>, unless it has no action time.</summary>
    public static void Serve(Treatment treatment, TreatmentInsulinContext? insulin)
    {
        if (insulin is not { Dia: > 0, Peak: > 0 })
            return;

        var icfg = new Dictionary<string, object>
        {
            [Label] = insulin.InsulinName,
            [EndTime] = (long)Math.Round(ScaledRounding.Round(insulin.Dia, 1) * MillisPerHour),
            [PeakTime] = insulin.Peak * MillisPerMinute,
        };
        if (insulin.Concentration is { } units)
            icfg[Concentration] = units / 100.0;
        (treatment.AdditionalProperties ??= [])[Field] = JsonSerializer.SerializeToElement(icfg);
    }

    /// <summary>
    /// <paramref name="sent"/>, or <paramref name="stored"/> when that is what it was served from: a client that sends back
    /// what it read changes no insulin, and the served form lacks the curve and the link to the person's insulin.
    /// </summary>
    public static TreatmentInsulinContext? KeepUnlessChanged(TreatmentInsulinContext? sent, TreatmentInsulinContext? stored) =>
        sent is not null && stored is not null
        && sent.InsulinName == stored.InsulinName && sent.Peak == stored.Peak && sent.Concentration == stored.Concentration
        && sent.Dia == ScaledRounding.Round(stored.Dia, 1)
            ? stored
            : sent;
}
