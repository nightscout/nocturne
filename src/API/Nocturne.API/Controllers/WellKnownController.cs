using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenApi.Remote.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Constants;

namespace Nocturne.API.Controllers;

/// <summary>
/// Discovery documents for this server's OAuth 2.0 authorization server. Clients read the OAuth 2.0
/// server metadata, or the same metadata in the OpenID provider format. The key set document lists
/// the signing algorithm and holds no key material.
/// </summary>
/// <remarks>
/// Nocturne acts as its own OAuth 2.0 issuer. It is not an OpenID provider: it issues no ID token,
/// has no UserInfo endpoint and accepts no <c>openid</c> scope.
///
/// <list type="bullet">
///   <item><description><c>GET /.well-known/oauth-authorization-server</c> — RFC 8414 server metadata.</description></item>
///   <item><description><c>GET /.well-known/openid-configuration</c> — the same server as OpenID Connect Discovery 1.0 provider metadata, for clients that look for it there.</description></item>
///   <item><description><c>GET /.well-known/jwks.json</c> — JSON Web Key Set used to verify JWT signatures.</description></item>
/// </list>
///
/// The endpoints are <see cref="AllowAnonymousAttribute"/> and are consumed by OAuth clients during
/// the dynamic discovery phase. The issuer URL and signing key are derived from <see cref="JwtOptions"/>.
/// </remarks>
/// <seealso cref="JwtOptions"/>
[ApiController]
[Route(".well-known")]
[System.ComponentModel.DisplayName("Discovery Documents")]
[Tags("Authentication")]
[ClientPropertyName("oidcDiscovery")]
[AllowAnonymous]
public class WellKnownController : ControllerBase
{
    private readonly JwtOptions _jwtOptions;
    private readonly BaseDomainOptions _baseDomain;

    /// <summary>
    /// Creates a new instance of WellKnownController
    /// </summary>
    public WellKnownController(
        IOptions<JwtOptions> jwtOptions,
        IOptions<BaseDomainOptions> baseDomainOptions
    )
    {
        _jwtOptions = jwtOptions.Value;
        _baseDomain = baseDomainOptions.Value;
    }

    /// <summary>
    /// The endpoints both documents advertise, relative to the base URL.
    /// </summary>
    private static class EndpointPaths
    {
        public const string Authorization = "/api/oauth/authorize";
        public const string Token = "/api/oauth/token";
        public const string DeviceAuthorization = "/api/oauth/device";
        public const string Revocation = "/api/oauth/revoke";
        public const string Registration = "/api/oauth/register";
        public const string KeySet = "/.well-known/jwks.json";
    }

    /// <summary>
    /// What the endpoints of <see cref="Authentication.OAuthController"/> accept.
    /// </summary>
    private static class Supported
    {
        public static readonly string[] ResponseTypes = ["code"];

        public static readonly string[] GrantTypes =
        [
            "authorization_code",
            "refresh_token",
            "urn:ietf:params:oauth:grant-type:device_code",
        ];

        /// <summary>Every client is public, so the token endpoint authenticates none.</summary>
        public static readonly string[] TokenEndpointAuthMethods = ["none"];

        /// <summary>
        /// The revocation endpoint is anonymous. Stated because an absent member reads as
        /// <c>client_secret_basic</c> (RFC 8414 section 2).
        /// </summary>
        public static readonly string[] RevocationEndpointAuthMethods = ["none"];

        public static readonly string[] CodeChallengeMethods = ["S256"];

        /// <summary>
        /// Authorize returns the code in the query of the redirect URI. Stated because an absent
        /// member reads as <c>query</c> and <c>fragment</c> (RFC 8414 section 2).
        /// </summary>
        public static readonly string[] ResponseModes = ["query"];

        public static readonly OAuthScope[] Scopes = Enum.GetValues<OAuthScope>();

        /// <summary><see cref="Scopes"/> as they go on the wire.</summary>
        public static readonly string[] ScopeNames =
            JsonSerializer.SerializeToElement(Scopes).Deserialize<string[]>()!;
    }

    /// <summary>
    /// OpenID Connect Discovery Document
    /// </summary>
    /// <remarks>
    /// <c>subject_types_supported</c> and <c>id_token_signing_alg_values_supported</c> are required
    /// of an OpenID provider, which this server is not (<see cref="WellKnownController"/>). They
    /// state what holds for the access token: its <c>sub</c> is the same for every client, and it
    /// is signed with the algorithm the key set names.
    /// </remarks>
    [HttpGet("openid-configuration")]
    [ProducesResponseType(typeof(OpenIdConfiguration), StatusCodes.Status200OK)]
    public ActionResult<OpenIdConfiguration> GetOpenIdConfiguration()
    {
        var baseUrl = GetBaseUrl();

        return Ok(
            new OpenIdConfiguration
            {
                Issuer = _jwtOptions.Issuer,
                AuthorizationEndpoint = $"{baseUrl}{EndpointPaths.Authorization}",
                TokenEndpoint = $"{baseUrl}{EndpointPaths.Token}",
                DeviceAuthorizationEndpoint = $"{baseUrl}{EndpointPaths.DeviceAuthorization}",
                RevocationEndpoint = $"{baseUrl}{EndpointPaths.Revocation}",
                RegistrationEndpoint = $"{baseUrl}{EndpointPaths.Registration}",
                JwksUri = $"{baseUrl}{EndpointPaths.KeySet}",
                ScopesSupported = Supported.ScopeNames,
                ResponseTypesSupported = Supported.ResponseTypes,
                ResponseModesSupported = Supported.ResponseModes,
                GrantTypesSupported = Supported.GrantTypes,
                SubjectTypesSupported = new[] { "public" },
                IdTokenSigningAlgValuesSupported = new[] { "HS256" },
                TokenEndpointAuthMethodsSupported = Supported.TokenEndpointAuthMethods,
                RevocationEndpointAuthMethodsSupported = Supported.RevocationEndpointAuthMethods,
                CodeChallengeMethodsSupported = Supported.CodeChallengeMethods,
                ServiceDocumentation = "https://github.com/nightscout/nocturne",
            }
        );
    }

    /// <summary>
    /// JSON Web Key Set (JWKS) - for token signature verification
    /// Note: Since we use HMAC symmetric keys, we only expose the algorithm info
    /// Actual key verification happens server-side
    /// </summary>
    [HttpGet("jwks.json")]
    [ProducesResponseType(typeof(JsonWebKeySet), StatusCodes.Status200OK)]
    public ActionResult<JsonWebKeySet> GetJwks()
    {
        // For HMAC, we don't expose the actual key - just indicate the algorithm
        // This is primarily for documentation purposes
        // Actual token validation uses the server-side secret
        return Ok(
            new JsonWebKeySet
            {
                Keys = new[]
                {
                    new JsonWebKey
                    {
                        Kty = "oct",
                        Use = "sig",
                        Alg = "HS256",
                        Kid = "nocturne-local-key-1",
                    },
                },
            }
        );
    }

    /// <summary>
    /// OAuth 2.0 Authorization Server Metadata (RFC 8414).
    /// Includes Nocturne's OAuth scope taxonomy and supported grant types.
    /// </summary>
    [HttpGet("oauth-authorization-server")]
    [ProducesResponseType(typeof(OAuthAuthorizationServerMetadata), StatusCodes.Status200OK)]
    public ActionResult<OAuthAuthorizationServerMetadata> GetOAuthMetadata()
    {
        var baseUrl = GetBaseUrl();

        return Ok(
            new OAuthAuthorizationServerMetadata
            {
                Issuer = _jwtOptions.Issuer,
                AuthorizationEndpoint = $"{baseUrl}{EndpointPaths.Authorization}",
                TokenEndpoint = $"{baseUrl}{EndpointPaths.Token}",
                DeviceAuthorizationEndpoint = $"{baseUrl}{EndpointPaths.DeviceAuthorization}",
                RevocationEndpoint = $"{baseUrl}{EndpointPaths.Revocation}",
                // Introspection is first-party self-introspection: the caller authenticates with
                // its own session or bearer credential, not a client secret, and there is no
                // registered token_endpoint_auth_method that describes that. It is left out of the
                // advertised metadata so an external resource server reading discovery does not
                // treat it as a client-authenticated RFC 7662 endpoint and get an undocumented 401.
                RegistrationEndpoint = $"{baseUrl}{EndpointPaths.Registration}",
                JwksUri = $"{baseUrl}{EndpointPaths.KeySet}",
                ResponseTypesSupported = Supported.ResponseTypes,
                ResponseModesSupported = Supported.ResponseModes,
                GrantTypesSupported = Supported.GrantTypes,
                TokenEndpointAuthMethodsSupported = Supported.TokenEndpointAuthMethods,
                RevocationEndpointAuthMethodsSupported = Supported.RevocationEndpointAuthMethods,
                ScopesSupported = Supported.Scopes,
                CodeChallengeMethodsSupported = Supported.CodeChallengeMethods,
                ServiceDocumentation = "https://github.com/nightscout/nocturne",
            }
        );
    }

    /// <summary>
    /// The origin that serves the advertised endpoints for the site this request resolved to.
    /// </summary>
    /// <remarks>
    /// A site answers <c>/api/oauth/*</c> on its own host. The apex answers them only as the sole
    /// site of a single-site install, which may serve no subdomain, so a request there keeps the
    /// apex. The request host only chooses between the two: the origin is the configured base
    /// domain and the resolved site's slug. A public share host advertises its site's origin
    /// too, since it honours no credential and no authorization can complete on it.
    /// </remarks>
    private string GetBaseUrl()
    {
        var onSubdomain =
            SubdomainParser.Extract(Request.Host.Host, _baseDomain.BaseDomain) is not null;
        var origin = onSubdomain && HttpContext.GetTenantContext() is { } site
            ? _baseDomain.TenantOrigin(site.Slug)
            : _baseDomain.PublicOrigin;

        return origin ?? $"{Request.PublicScheme()}://{Request.Host}";
    }
}

#region Response Models

/// <summary>
/// OpenID Connect Discovery Document
/// See: https://openid.net/specs/openid-connect-discovery-1_0.html
/// </summary>
/// <remarks>
/// Discovery metadata member names are fixed by the specifications, so every member is pinned
/// with <see cref="JsonPropertyNameAttribute"/> rather than left to the camelCase policy MVC
/// applies by default. Pinning them on the model also keeps the generated OpenAPI schema — and
/// therefore the generated clients — describing the names that actually go on the wire.
///
/// Discovery also requires absent optional metadata to be omitted rather than sent as
/// <c>null</c>, so every optional member carries <see cref="JsonIgnoreAttribute"/> with
/// <see cref="JsonIgnoreCondition.WhenWritingNull"/>.
/// </remarks>
public class OpenIdConfiguration
{
    [JsonPropertyName("issuer")]
    public string Issuer { get; set; } = string.Empty;

    [JsonPropertyName("authorization_endpoint")]
    public string AuthorizationEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("token_endpoint")]
    public string TokenEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("device_authorization_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceAuthorizationEndpoint { get; set; }

    [JsonPropertyName("revocation_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RevocationEndpoint { get; set; }

    [JsonPropertyName("userinfo_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserinfoEndpoint { get; set; }

    [JsonPropertyName("jwks_uri")]
    public string JwksUri { get; set; } = string.Empty;

    [JsonPropertyName("registration_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RegistrationEndpoint { get; set; }

    [JsonPropertyName("end_session_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EndSessionEndpoint { get; set; }

    [JsonPropertyName("scopes_supported")]
    public string[] ScopesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("response_types_supported")]
    public string[] ResponseTypesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("response_modes_supported")]
    public string[] ResponseModesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("grant_types_supported")]
    public string[] GrantTypesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("subject_types_supported")]
    public string[] SubjectTypesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("id_token_signing_alg_values_supported")]
    public string[] IdTokenSigningAlgValuesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("token_endpoint_auth_methods_supported")]
    public string[] TokenEndpointAuthMethodsSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("revocation_endpoint_auth_methods_supported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RevocationEndpointAuthMethodsSupported { get; set; }

    [JsonPropertyName("claims_supported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ClaimsSupported { get; set; }

    [JsonPropertyName("code_challenge_methods_supported")]
    public string[] CodeChallengeMethodsSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("service_documentation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServiceDocumentation { get; set; }
}

/// <summary>
/// JSON Web Key Set
/// </summary>
public class JsonWebKeySet
{
    public JsonWebKey[] Keys { get; set; } = Array.Empty<JsonWebKey>();
}

/// <summary>
/// JSON Web Key
/// </summary>
public class JsonWebKey
{
    public string Kty { get; set; } = string.Empty;
    public string? Use { get; set; }
    public string? Alg { get; set; }
    public string? Kid { get; set; }
    public string? N { get; set; } // RSA modulus
    public string? E { get; set; } // RSA exponent
}

/// <summary>
/// OAuth 2.0 Authorization Server Metadata
/// See: https://datatracker.ietf.org/doc/html/rfc8414
/// </summary>
public class OAuthAuthorizationServerMetadata
{
    [JsonPropertyName("issuer")]
    public string Issuer { get; set; } = string.Empty;

    [JsonPropertyName("authorization_endpoint")]
    public string AuthorizationEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("token_endpoint")]
    public string TokenEndpoint { get; set; } = string.Empty;

    [JsonPropertyName("device_authorization_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceAuthorizationEndpoint { get; set; }

    [JsonPropertyName("revocation_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RevocationEndpoint { get; set; }

    [JsonPropertyName("introspection_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IntrospectionEndpoint { get; set; }

    [JsonPropertyName("registration_endpoint")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RegistrationEndpoint { get; set; }

    [JsonPropertyName("jwks_uri")]
    public string JwksUri { get; set; } = string.Empty;

    [JsonPropertyName("response_types_supported")]
    public string[] ResponseTypesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("response_modes_supported")]
    public string[] ResponseModesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("grant_types_supported")]
    public string[] GrantTypesSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("token_endpoint_auth_methods_supported")]
    public string[] TokenEndpointAuthMethodsSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("revocation_endpoint_auth_methods_supported")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RevocationEndpointAuthMethodsSupported { get; set; }

    [JsonPropertyName("scopes_supported")]
    public OAuthScope[] ScopesSupported { get; set; } = Array.Empty<OAuthScope>();

    [JsonPropertyName("code_challenge_methods_supported")]
    public string[] CodeChallengeMethodsSupported { get; set; } = Array.Empty<string>();

    [JsonPropertyName("service_documentation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServiceDocumentation { get; set; }
}

#endregion
