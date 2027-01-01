using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Tv.Core.Sites;

internal static class SiteJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync().ConfigureAwait(false), Options)
        ?? throw new JsonException("The site answered with nothing.");

    /// <summary>
    /// A token or client id of the site, which the TV writes to JSON again. OAuth has only printable ASCII in them,
    /// and the TV's own encoder, which has a known flaw, is to get nothing else that a site wrote.
    /// </summary>
    public static string Credential(string value) =>
        value.All(c => c is >= ' ' and <= '~') ? value : throw new JsonException("The site gave a credential with characters it may not have.");

    /// <summary>The code of the problem that <paramref name="response"/> describes, or null when it describes none.</summary>
    public static async Task<string?> ProblemCodeOf(HttpResponseMessage response)
    {
        try
        {
            return (await ReadAsync<Problem>(response).ConfigureAwait(false)).Code;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Marks a type that is read from JSON. The TV's own System.Text.Json fills only properties that can be set,
/// of a type it can make without arguments; anything else fails there and nowhere else.
/// </summary>
internal interface IReadFromJson;

internal sealed record Problem : IReadFromJson
{
    public string? Code { get; init; }
}

internal sealed record ClientRegistered : IReadFromJson
{
    [JsonPropertyName("client_id")]
    public string ClientId { get; init; } = "";
}

internal sealed record DeviceAuthorization : IReadFromJson
{
    [JsonPropertyName("device_code")]
    public string DeviceCode { get; init; } = "";

    [JsonPropertyName("user_code")]
    public string UserCode { get; init; } = "";

    [JsonPropertyName("verification_uri")]
    public string VerificationUri { get; init; } = "";

    [JsonPropertyName("verification_uri_complete")]
    public string? VerificationUriComplete { get; init; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; init; }

    [JsonPropertyName("interval")]
    public int Interval { get; init; }
}

internal sealed record TokenIssued : IReadFromJson
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; init; } = "";

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; init; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; init; }

    [JsonPropertyName("scope")]
    public string? Scope { get; init; }

    /// <summary>Whether the site let the TV acknowledge alerts, or null when it did not say.</summary>
    public bool? MayAcknowledge() => Scope?.Split(' ').Contains("alerts.readwrite");

    /// <summary>Whether the site lets the TV show insulin and carbs, or null when it did not say.</summary>
    public bool? MayChart() => Scope?.Split(' ').Contains("treatments.read");

    /// <summary>
    /// Whether the site lets the TV show alerts. It grants no more than the person who approved the TV may do
    /// themselves, and with less than this the TV would stay quiet as if all were well.
    /// </summary>
    public bool MayShow() =>
        Scope?.Split(' ') is not { } granted
        || (granted.Contains("device.notify") && (granted.Contains("alerts.read") || granted.Contains("alerts.readwrite")));
}

internal sealed record OAuthRefusal : IReadFromJson
{
    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>What the data hub answers. A refusal comes as an answer too, not as an error.</summary>
internal sealed record HubJoined : IReadFromJson
{
    public bool Success { get; init; }
}

/// <summary>The kinds of device a site can send alerts to.</summary>
internal sealed record DeviceCatalog : IReadFromJson
{
    public List<string>? Kinds { get; init; }
}

internal sealed record DeviceRegistered : IReadFromJson
{
    public Guid Id { get; init; }
}

internal sealed record AcknowledgementAnswer : IReadFromJson
{
    public string? Outcome { get; init; }
}

internal sealed record SessionAnswer : IReadFromJson
{
    public bool IsAuthenticated { get; init; }
    public DisplayPreferences? Preferences { get; init; }
    public string? DefaultGlucoseUnits { get; init; }
}

internal sealed record DisplayPreferences : IReadFromJson
{
    public string? GlucoseUnits { get; init; }
    public string? ColorTheme { get; init; }
    public string? GlucoseRangePalette { get; init; }
    public ForecastPreferences? Prediction { get; init; }
}

internal sealed record SummaryAnswer : IReadFromJson
{
    public GlucoseNow? Current { get; init; }
    public GlucoseNow[]? History { get; init; }
    public SummaryLimits? Thresholds { get; init; }
    public long StaleAfterMills { get; init; }
    public long ServerMills { get; init; }
}

internal sealed record SummaryLimits : IReadFromJson
{
    public double UrgentLow { get; init; }
    public double Low { get; init; }
    public double High { get; init; }
    public double UrgentHigh { get; init; }
}

internal sealed record GlucoseNow : IReadFromJson
{
    public double Sgv { get; init; }
    public string? Direction { get; init; }
    public double? Delta { get; init; }
    public string? Status { get; init; }
    public long Mills { get; init; }
    public string? OutsideSensorRange { get; init; }
}

internal sealed record DeviceIntent : IReadFromJson
{
    public string Intent { get; init; } = "";
    public Guid ExcursionId { get; init; }
    public string? RuleName { get; init; }
    public string? Severity { get; init; }
    public bool RequestedByRule { get; init; }
    public bool? AcknowledgesForEveryone { get; init; }
    public DateTimeOffset StartedAt { get; init; }
}
