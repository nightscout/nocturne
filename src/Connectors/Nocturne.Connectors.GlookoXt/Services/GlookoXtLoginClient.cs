using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.GlookoXt.Services;

public enum GlookoXtLoginOutcome
{
    Accepted,

    /// <summary>Glooko XT judged what the person entered and refused it.</summary>
    Refused,

    /// <summary>Glooko XT did not answer, or answered with a fault, which says nothing about what was entered.</summary>
    Unavailable,
}

/// <param name="Outcome">What became of the step.</param>
/// <param name="Token">The JWT of an accepted code; null for the password step.</param>
public sealed record GlookoXtLoginAnswer(GlookoXtLoginOutcome Outcome, string? Token = null);

/// <summary>
///     The two REST calls of the Glooko XT sign-in. The password step has Glooko XT email a one-time code, and only
///     the code step yields the JWT that the connector runs on. A person drives both; a sync never does.
/// </summary>
public class GlookoXtLoginClient(HttpClient httpClient, ILogger<GlookoXtLoginClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Checks the password and has Glooko XT email a code to the account.</summary>
    public async Task<GlookoXtLoginAnswer> RequestCodeAsync(string email, string password, CancellationToken ct = default)
    {
        var (outcome, body) = await SendAsync<GlookoXtPatientLoginResponse>(
            GlookoXtConstants.Endpoints.PatientLogin,
            new GlookoXtPatientLoginRequest { Email = email, Password = password }, ct);
        return new(outcome == GlookoXtLoginOutcome.Accepted && body?.Error is { Length: > 0 }
            ? GlookoXtLoginOutcome.Refused
            : outcome);
    }

    /// <summary>Trades the emailed code for the JWT.</summary>
    public async Task<GlookoXtLoginAnswer> RedeemCodeAsync(string email, string code, CancellationToken ct = default)
    {
        var (outcome, body) = await SendAsync<GlookoXtCodeAuthResponse>(
            GlookoXtConstants.Endpoints.CodeAuth, new GlookoXtCodeAuthRequest { Email = email, Code = code }, ct);
        if (outcome != GlookoXtLoginOutcome.Accepted)
            return new(outcome);
        return body?.Token?.Trim() is { Length: > 0 } token
            ? new(GlookoXtLoginOutcome.Accepted, token)
            : new(GlookoXtLoginOutcome.Refused);
    }

    private async Task<(GlookoXtLoginOutcome Outcome, T? Body)> SendAsync<T>(string path, object body, CancellationToken ct)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GlookoXtConstants.ServerUrl + path)
        {
            Content = JsonContent.Create(body, body.GetType(), options: Json),
        };
        request.Headers.TryAddWithoutValidation(GlookoXtConstants.AbTokenHeader, string.Empty);

        try
        {
            using var response = await httpClient.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest)
                return (GlookoXtLoginOutcome.Refused, null);
            if (response.IsSuccessStatusCode)
                return (GlookoXtLoginOutcome.Accepted, await response.Content.ReadFromJsonAsync<T>(Json, ct));

            logger.LogWarning("Glooko XT answered {Path} with {StatusCode}", path, (int)response.StatusCode);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Glooko XT did not answer {Path}", path);
        }

        return (GlookoXtLoginOutcome.Unavailable, null);
    }
}
