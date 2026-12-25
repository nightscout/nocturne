using System.Collections.Frozen;

namespace Nocturne.Core.Constants;

/// <summary>
/// How a data source that no connector registers is named: by the brand of the app that writes it, or
/// by a <see cref="DataSourceKind"/> when it has no brand. A connector's brand is its registration's
/// display name.
/// </summary>
/// <seealso cref="DataSources"/>
public static class DataSourceNames
{
    /// <summary>
    /// The brand names of the uploader and AID apps, and the devices, that no connector registers. Every
    /// app on the uploader setup list is named here, under its id.
    /// </summary>
    public static readonly FrozenDictionary<string, string> Brands = new Dictionary<string, string>(
        StringComparer.OrdinalIgnoreCase
    )
    {
        [DataSources.XDrip] = "xDrip+",
        [DataSources.Spike] = "Spike",
        [DataSources.Loop] = "Loop",
        [DataSources.OpenAps] = "OpenAPS",
        [DataSources.AndroidAps] = "AndroidAPS",
        [DataSources.IAps] = "iAPS",
        [DataSources.Trio] = "Trio",
        [DataSources.Rockit] = "Rockit",
        [DataSources.XDrip4iOS] = "xDrip4iOS",
        [DataSources.Juggluco] = "Juggluco",
        [DataSources.GlucoTracker] = "GlucoTracker",
        [DataSources.Omnipod] = "Omnipod",
        [DataSources.NightscoutUploader] = "Nightscout Uploader",
        [DataSources.Prelude] = "Prelude",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How the apps sign what they upload with no data source: the words, in lower case, that the
    /// <c>app</c> or <c>enteredBy</c> of such a record starts with. The longest that fits names the app.
    /// Unlike <c>DataSourceService.RecognizedSources</c>, which looks for a word anywhere in a device
    /// string, it must not take a person's name for an app.
    /// </summary>
    public static readonly FrozenDictionary<string, string[]> AppSignatures = new Dictionary<string, string[]>(
        StringComparer.OrdinalIgnoreCase
    )
    {
        [DataSources.Loop] = ["loop"],
        [DataSources.OpenAps] = ["openaps"],
        [DataSources.AndroidAps] = ["openaps://androidaps", "openaps://aaps", "androidaps", "aaps"],
        [DataSources.IAps] = ["iaps", "freeaps"],
        [DataSources.Trio] = ["trio"],
        [DataSources.Rockit] = ["rockit"],
        [DataSources.XDrip] = ["xdrip"],
        [DataSources.XDrip4iOS] = ["xdrip4ios", "xdripswift"],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The source id of the app whose signature (<see cref="AppSignatures"/>) <paramref name="signed"/>, the
    /// <c>app</c> or <c>enteredBy</c> of a record, starts with as a whole word, or null when it is no app's: a
    /// person called Loopy is not Loop.
    /// </summary>
    public static string? AppSigned(string? signed)
    {
        if (string.IsNullOrWhiteSpace(signed))
            return null;

        var text = signed.TrimStart();
        return AppSignatures
            .SelectMany(app => app.Value, (app, signature) => (App: app.Key, Signature: signature))
            .Where(s => text.StartsWith(s.Signature, StringComparison.OrdinalIgnoreCase)
                && (text.Length == s.Signature.Length || !char.IsLetter(text[s.Signature.Length])))
            .OrderByDescending(s => s.Signature.Length)
            .Select(s => s.App)
            .FirstOrDefault();
    }

    /// <summary>The kinds of the sources that have no brand.</summary>
    public static readonly FrozenDictionary<string, DataSourceKind> Kinds = new Dictionary<string, DataSourceKind>(
        StringComparer.OrdinalIgnoreCase
    )
    {
        [DataSources.ManualEntry] = DataSourceKind.ManualEntry,
        [DataSources.Careportal] = DataSourceKind.Careportal,
        [DataSources.ApiClient] = DataSourceKind.ApiClient,
        [DataSources.MongoDbImport] = DataSourceKind.MongoDbImport,
        [DataSources.NightscoutApiImport] = DataSourceKind.NightscoutApiImport,
        [DataSources.CsvImport] = DataSourceKind.CsvImport,
        [DataSources.TidepoolImport] = DataSourceKind.TidepoolImport,
        [DataSources.System] = DataSourceKind.System,
        [DataSources.WebSocket] = DataSourceKind.WebSocket,
        [DataSources.Tracker] = DataSourceKind.Tracker,
        [DataSources.SensorSessionInference] = DataSourceKind.SensorSessionInference,
        [DataSources.DemoService] = DataSourceKind.Demo,
        [DataSources.Testing] = DataSourceKind.Testing,
        [DataSources.Unknown] = DataSourceKind.Unknown,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
}
