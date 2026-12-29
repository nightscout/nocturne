using System.Net;
using System.Text;
using Nocturne.Connectors.CareLink.Configurations;

namespace Nocturne.Connectors.CareLink.Tests.Services;

/// <summary>
/// Serves the CareLink discovery config, the Auth0 SSO config it points to, and the Auth0 token
/// endpoint, with a patient's own account behind it, recording every request so tests can assert on method, URL, headers and body.
/// </summary>
internal sealed class CareLinkFakeHandler : HttpMessageHandler
{
    internal const string SsoConfigUrl = "https://carelink.example/configs/v1/carepartner_auth0_sso_config.json";
    internal const string LoginHost = "carelink-login.minimed.eu";
    internal const string ClientId = "discovered-client-id";
    internal const string Audience = "carepartner.patient.ous";
    internal const string TokenUrl = $"https://{LoginHost}/oauth/token";

    internal sealed record RecordedRequest(HttpMethod Method, string Url, string? UserAgent, string? Body);

    internal sealed record AuthorizeResponse(HttpStatusCode Status, string? Location, string? Body);

    internal List<RecordedRequest> Requests { get; } = [];

    /// <summary>
    /// Served in order to GETs under <c>/authorize</c>; the last entry repeats once exhausted.
    /// Empty leaves that endpoint unmodelled.
    /// </summary>
    internal IReadOnlyList<AuthorizeResponse> AuthorizeResponses { get; init; } = [];

    /// <summary>URL the credential POST is answered with <see cref="AuthCodeRedirect"/>.</summary>
    internal string? CredentialPostUrl { get; init; }

    /// <summary>Location the credential POST redirects to; its <c>code</c> is the captured auth code.</summary>
    internal string AuthCodeRedirect { get; init; } = "com.medtronic.carepartner:/sso?code=test-auth-code";

    private int _authorizeResponseIndex;

    internal string TokenResponseJson { get; init; } =
        """{"access_token":"new-access-token","refresh_token":"rotated-refresh-token"}""";

    /// <summary>Status served for any URL the fake does not model.</summary>
    internal HttpStatusCode UnmodelledStatus { get; init; } = HttpStatusCode.NotFound;

    /// <summary>Body for the monitor endpoint; when null that endpoint is left unmodelled like the others.</summary>
    internal string? MonitorDataJson { get; init; }

    internal const string PeriodicDataUrl = "https://clcloud.example/connect/carepartner/v6/display/message";

    /// <summary>
    /// Body for the periodic data endpoint. When set, country settings are served and point at
    /// <see cref="PeriodicDataUrl"/>; when null both stay unmodelled.
    /// </summary>
    internal string? PeriodicDataJson { get; init; }

    /// <summary>Body for the Auth0 authorize endpoint; when null that endpoint stays unmodelled (404).</summary>
    internal string? AuthorizeBody { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(
            request.Method,
            url,
            request.Headers.UserAgent.Count > 0 ? request.Headers.UserAgent.ToString() : null,
            body));

        if (url.EndsWith(CareLinkConstants.Endpoints.UsersMe, StringComparison.Ordinal))
            return Json("""{ "id": "own-id", "role": "PATIENT" }""");

        if (url.Contains("/discover/", StringComparison.Ordinal))
            return Json($$"""
                {"CP":[{"region":"EU","Auth0SSOConfiguration":"{{SsoConfigUrl}}"}]}
                """);

        if (url == SsoConfigUrl)
            return Json($$"""
                {
                  "server": { "hostname": "{{LoginHost}}", "port": 443, "prefix": "" },
                  "client": {
                    "client_id": "{{ClientId}}",
                    "scope": "profile openid offline_access",
                    "audience": "{{Audience}}",
                    "redirect_uri": "com.medtronic.carepartner:/sso"
                  },
                  "system_endpoints": {
                    "authorization_endpoint_path": "/authorize",
                    "token_endpoint_path": "/oauth/token"
                  }
                }
                """);

        if (request.Method == HttpMethod.Get
            && url.StartsWith($"https://{LoginHost}/authorize", StringComparison.Ordinal)
            && AuthorizeResponses.Count > 0)
            return ServeAuthorizeResponse();

        if (CredentialPostUrl is not null && request.Method == HttpMethod.Post && url == CredentialPostUrl)
            return new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri(AuthCodeRedirect) },
            };

        if (url.EndsWith("/oauth/token", StringComparison.Ordinal))
            return Json(TokenResponseJson);

        if (AuthorizeBody is not null && url.Contains("/authorize", StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(AuthorizeBody, Encoding.UTF8, "text/html")
            };

        if (MonitorDataJson is not null
            && url.EndsWith(CareLinkConstants.Endpoints.MonitorData, StringComparison.Ordinal))
            return Json(MonitorDataJson);

        if (PeriodicDataJson is not null)
        {
            if (url.Contains(CareLinkConstants.Endpoints.CountrySettings, StringComparison.Ordinal))
                return Json($$"""{"blePereodicDataEndpoint":"{{PeriodicDataUrl}}"}""");
            if (request.Method == HttpMethod.Post && url == PeriodicDataUrl)
                return Json(PeriodicDataJson);
        }

        return new HttpResponseMessage(UnmodelledStatus);
    }

    private HttpResponseMessage ServeAuthorizeResponse()
    {
        var spec = AuthorizeResponses[Math.Min(_authorizeResponseIndex, AuthorizeResponses.Count - 1)];
        _authorizeResponseIndex++;

        var response = new HttpResponseMessage(spec.Status);
        if (spec.Location is not null)
            response.Headers.Location = new Uri(spec.Location, UriKind.RelativeOrAbsolute);
        if (spec.Body is not null)
            response.Content = new StringContent(spec.Body, Encoding.UTF8, "text/html");
        return response;
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
