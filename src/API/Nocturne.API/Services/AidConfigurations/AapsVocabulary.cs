using System.Globalization;
using System.Text.Json;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.AidConfigurations;

/// <summary>
/// Puts what AAPS 3.4 and AAPS 4.0 send in one form, so that the same value reads the same from both: a plugin by its
/// class name, a setting as the number or boolean it is, glucose in mg/dL.
/// </summary>
/// <remarks>
/// The history stores what was sent, so a correction here also corrects the past. An unknown value stays as sent. In
/// simple mode the two still differ: AAPS 3.4 sends the default it uses then, AAPS 4.0 the value the person once set.
/// </remarks>
internal static class AapsVocabulary
{
    private static readonly Dictionary<string, string> ApsPlugins = new(StringComparer.Ordinal)
    {
        ["AMA"] = "OpenAPSAMAPlugin",
        ["SMB"] = "OpenAPSSMBPlugin",
        ["AUTO_ISF"] = "OpenAPSAutoISFPlugin",
    };

    private static readonly Dictionary<string, string> SensitivityPlugins = new(StringComparer.Ordinal)
    {
        ["0"] = "SensitivityAAPSPlugin",
        ["1"] = "SensitivityWeightedAveragePlugin",
        ["2"] = "SensitivityOref1Plugin",
    };

    private static readonly Dictionary<string, string> InsulinPlugins = new(StringComparer.Ordinal)
    {
        ["2"] = "InsulinOrefRapidActingPlugin",
        ["3"] = "InsulinOrefUltraRapidActingPlugin",
        ["4"] = "InsulinOrefFreePeakPlugin",
        ["5"] = "InsulinLyumjevPlugin",
    };

    /// <summary>
    /// The glucose settings AAPS stores in the unit the person uses, with the value from which it reads one as mg/dL.
    /// </summary>
    private static readonly Dictionary<string, decimal> MgdlFrom = new(StringComparer.Ordinal)
    {
        ["lgsThreshold"] = 36m,
        ["openapsama_smb_delivery_ratio_bg_range"] = 10m,
    };

    public static AidConfiguration Read(AidConfiguration sent) => sent with
    {
        ApsPlugin = Named(ApsPlugins, sent.ApsPlugin),
        SensitivityPlugin = Named(SensitivityPlugins, sent.SensitivityPlugin),
        InsulinPlugin = Named(InsulinPlugins, sent.InsulinPlugin),
        Settings = sent.Settings.ToDictionary(s => s.Key, s => Typed(s.Key, s.Value), StringComparer.Ordinal),
    };

    private static string? Named(Dictionary<string, string> names, string? sent) =>
        sent is null ? null : names.GetValueOrDefault(sent, sent);

    private static JsonElement Typed(string name, JsonElement sent)
    {
        if (sent.ValueKind == JsonValueKind.String)
        {
            var text = sent.GetString()!;
            if (text is "true" or "false")
                return JsonSerializer.SerializeToElement(text == "true");
            if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                sent = JsonSerializer.SerializeToElement(number);
        }

        return sent.ValueKind == JsonValueKind.Number && MgdlFrom.TryGetValue(name, out var mgdlFrom)
            && sent.TryGetDecimal(out var glucose) && glucose > 0 && glucose < mgdlFrom
                ? JsonSerializer.SerializeToElement(glucose * GlucoseConstants.MgdlPerMmolDecimal)
                : sent;
    }
}
