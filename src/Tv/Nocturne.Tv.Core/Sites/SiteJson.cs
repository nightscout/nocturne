using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nocturne.Tv.Core.Sites;

internal static class SiteJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync().ConfigureAwait(false), Options)
        ?? throw new JsonException("The site answered with nothing.");
}

internal sealed record ClientRegistered([property: JsonPropertyName("client_id")] string ClientId);

internal sealed record DeviceAuthorization(
    [property: JsonPropertyName("device_code")] string DeviceCode,
    [property: JsonPropertyName("user_code")] string UserCode,
    [property: JsonPropertyName("verification_uri")] string VerificationUri,
    [property: JsonPropertyName("verification_uri_complete")] string? VerificationUriComplete,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("interval")] int Interval);

internal sealed record TokenIssued(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken);

internal sealed record OAuthRefusal([property: JsonPropertyName("error")] string? Error);

internal sealed record DeviceRegistered(Guid Id);

internal sealed record AcknowledgementAnswer(string? Outcome);

internal sealed record DeviceIntent(
    string Intent,
    Guid ExcursionId,
    string? RuleName,
    string? Severity,
    bool RequestedByRule,
    bool? AcknowledgesForEveryone,
    DateTimeOffset StartedAt);
