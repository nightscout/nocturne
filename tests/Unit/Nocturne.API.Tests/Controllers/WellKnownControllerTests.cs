using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Controllers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

/// <summary>
/// Covers the OIDC discovery documents and the key set they point relying parties at.
/// </summary>
public sealed class WellKnownControllerTests
    : IClassFixture<AuthenticationTestFactory>,
        IClassFixture<WellKnownControllerTests.SingleSiteFactory>,
        IClassFixture<WellKnownControllerTests.MultiSiteFactory>
{
    private const string BaseDomain = "nocturne.test";
    private const string SiteSlug = "default";
    private const string OtherSiteSlug = "second";
    private const string ShareToken = "sharedlink";
    private const string ForeignHost = "attacker.example";

    /// <summary>The seeded site, alone on a deployment with a base domain.</summary>
    public class SingleSiteFactory : AuthenticationTestFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration(
                (_, config) =>
                    config.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            [BaseDomainOptions.ConfigKey] = BaseDomain,
                        }
                    )
            );
        }

        public HttpClient CreateClientOn(string host) =>
            CreateClient(
                new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"http://{host}") }
            );
    }

    /// <summary>
    /// The seeded site with a public share link, beside a second site, so the apex resolves
    /// neither.
    /// </summary>
    public sealed class MultiSiteFactory : SingleSiteFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(_ =>
            {
                using var db = new NocturneDbContext(
                    SqliteNpgsqlCompat
                        .Apply(
                            new DbContextOptionsBuilder<NocturneDbContext>()
                                .UseSqlite(Connection)
                                .ConfigureWarnings(w =>
                                    w.Ignore(RelationalEventId.PendingModelChangesWarning)
                                )
                        )
                        .Options
                );
                db.Tenants.Single().ShareToken = CredentialHash.ShareToken(ShareToken);
                db.Tenants.Add(
                    new TenantEntity
                    {
                        Id = Guid.CreateVersion7(),
                        Slug = OtherSiteSlug,
                        DisplayName = "Second",
                        IsActive = true,
                    }
                );
                db.SaveChanges();
            });
        }
    }

    private static readonly JsonSerializerOptions CaseInsensitive =
        new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Member names every relying party looks for, spelled as OpenID Connect Discovery 1.0 and
    /// RFC 8414 spell them. Both documents carry all of these.
    /// </summary>
    private static readonly string[] SpecifiedMemberNames =
    [
        "issuer",
        "authorization_endpoint",
        "token_endpoint",
        "jwks_uri",
        "scopes_supported",
        "response_types_supported",
        "grant_types_supported",
        "token_endpoint_auth_methods_supported",
        "code_challenge_methods_supported",
        "service_documentation",
    ];

    /// <summary>
    /// The grant types of the IANA OAuth URI and RFC 7591 registries, each of which the token
    /// endpoint either accepts or refuses as unsupported.
    /// </summary>
    private static readonly string[] RegisteredGrantTypes =
    [
        "authorization_code",
        "implicit",
        "password",
        "client_credentials",
        "refresh_token",
        "urn:ietf:params:oauth:grant-type:jwt-bearer",
        "urn:ietf:params:oauth:grant-type:saml2-bearer",
        "urn:ietf:params:oauth:grant-type:device_code",
        "urn:ietf:params:oauth:grant-type:token-exchange",
        "urn:openid:params:grant-type:ciba",
    ];

    /// <summary>The response types of the IANA OAuth Authorization Endpoint registry.</summary>
    private static readonly string[] RegisteredResponseTypes =
    [
        "code",
        "token",
        "id_token",
        "none",
        "code token",
        "code id_token",
        "id_token token",
        "code id_token token",
    ];

    private readonly HttpClient _client;
    private readonly IServiceProvider _services;
    private readonly SingleSiteFactory _singleSite;
    private readonly MultiSiteFactory _multiSite;

    public WellKnownControllerTests(
        AuthenticationTestFactory factory,
        SingleSiteFactory singleSite,
        MultiSiteFactory multiSite
    )
    {
        _client = factory.CreateClient();
        _services = factory.Services;
        _singleSite = singleSite;
        _multiSite = multiSite;
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Site_host_among_several_sites_advertises_endpoints_that_site_serves(
        string discoveryPath
    )
    {
        using var client = _multiSite.CreateClientOn($"{SiteSlug}.{BaseDomain}");
        using var discovery = await GetDiscoveryDocumentAsync(client, discoveryPath);

        AdvertisedOriginsOf(discovery)
            .Should()
            .OnlyContain(endpoint => endpoint.Value == $"https://{SiteSlug}.{BaseDomain}");

        var authorization = await client.GetAsync(
            discovery.RootElement.GetProperty("authorization_endpoint").GetString()
        );
        authorization
            .StatusCode.Should()
            .NotBe(HttpStatusCode.NotFound, "the apex of several sites resolves none of them");
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Site_host_among_several_sites_answers_on_the_device_registration_and_revocation_endpoints_it_advertises(
        string discoveryPath
    )
    {
        using var client = _multiSite.CreateClientOn($"{SiteSlug}.{BaseDomain}");
        using var discovery = await GetDiscoveryDocumentAsync(client, discoveryPath);
        string Advertised(string member) => discovery.RootElement.GetProperty(member).GetString()!;

        // A refusal of the scope comes from the endpoint itself, so the endpoint answered here.
        using var deviceRequest = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["client_id"] = "client", ["scope"] = "not-a-scope" }
        );
        using var device = await client.PostAsync(
            Advertised("device_authorization_endpoint"),
            deviceRequest
        );
        (await OAuthErrorOf(device)).Should().Be("invalid_scope");

        using var registration = await client.PostAsJsonAsync(
            Advertised("registration_endpoint"),
            new { scope = "not-a-scope" }
        );
        (await OAuthErrorOf(registration)).Should().Be("invalid_client_metadata");

        using var revocationRequest = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["token"] = "x" }
        );
        using var revocation = await client.PostAsync(
            Advertised("revocation_endpoint"),
            revocationRequest
        );
        revocation
            .StatusCode.Should()
            .Be(HttpStatusCode.OK, "revocation answers 200 for a token it does not know");
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Revocation_endpoint_is_advertised_as_authenticating_no_client(
        string discoveryPath
    )
    {
        using var discovery = await GetDiscoveryDocumentAsync(discoveryPath);

        StringsOf(discovery, "revocation_endpoint_auth_methods_supported")
            .Should()
            .Equal(["none"], "an absent member means client_secret_basic");
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Apex_of_a_single_site_install_advertises_the_apex(string discoveryPath)
    {
        using var client = _singleSite.CreateClientOn(BaseDomain);
        using var discovery = await GetDiscoveryDocumentAsync(client, discoveryPath);

        AdvertisedOriginsOf(discovery)
            .Should()
            .OnlyContain(
                endpoint => endpoint.Value == $"https://{BaseDomain}",
                "a single-site install may serve no subdomain"
            );
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Share_host_advertises_the_origin_of_the_site_it_shares(string discoveryPath)
    {
        using var client = _multiSite.CreateClientOn($"{ShareToken}.share.{BaseDomain}");
        using var discovery = await GetDiscoveryDocumentAsync(client, discoveryPath);

        AdvertisedOriginsOf(discovery)
            .Should()
            .OnlyContain(
                endpoint => endpoint.Value == $"https://{SiteSlug}.{BaseDomain}",
                "a share host honours no credential, so no authorization completes on it"
            );
    }

    /// <summary>
    /// The API applies <c>X-Forwarded-Host</c> from any caller
    /// (<see cref="Nocturne.API.Extensions.NocturneForwardedHeadersExtensions"/>), so the host a
    /// document is requested on is the caller's to write. Sent on the site's own host: had the
    /// header been ignored, that host's origin would be the one advertised.
    /// </summary>
    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Forwarded_host_outside_the_base_domain_advertises_the_configured_apex(
        string discoveryPath
    )
    {
        using var client = _singleSite.CreateClientOn($"{SiteSlug}.{BaseDomain}");
        using var discovery = await GetDiscoveryDocumentAsync(client, discoveryPath, ForeignHost);

        AdvertisedOriginsOf(discovery)
            .Should()
            .OnlyContain(
                endpoint => endpoint.Value == $"https://{BaseDomain}",
                "a host outside the base domain reads as the apex, which serves the sole site"
            );
        discovery.RootElement.GetRawText().Should().NotContain(ForeignHost);
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Forwarded_host_of_another_site_advertises_that_sites_configured_origin(
        string discoveryPath
    )
    {
        using var client = _multiSite.CreateClientOn($"{SiteSlug}.{BaseDomain}");
        using var discovery = await GetDiscoveryDocumentAsync(
            client,
            discoveryPath,
            forwardedHost: $"{OtherSiteSlug}.{BaseDomain}:8443"
        );

        AdvertisedOriginsOf(discovery)
            .Should()
            .OnlyContain(
                endpoint => endpoint.Value == $"https://{OtherSiteSlug}.{BaseDomain}",
                "the forwarded host selects the site, and its port and scheme select nothing"
            );
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Forwarded_host_outside_the_base_domain_is_answered_for_no_site_among_several(
        string discoveryPath
    )
    {
        using var client = _multiSite.CreateClientOn($"{SiteSlug}.{BaseDomain}");
        using var response = await GetAsync(client, discoveryPath, ForeignHost);

        response
            .StatusCode.Should()
            .Be(
                HttpStatusCode.NotFound,
                "a host outside the base domain reads as the apex, which resolves none of several sites"
            );
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Without_a_base_domain_the_request_host_is_advertised(string discoveryPath)
    {
        using var discovery = await GetDiscoveryDocumentAsync(discoveryPath);

        AdvertisedOriginsOf(discovery)
            .Should()
            .OnlyContain(endpoint => endpoint.Value == "http://localhost");
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Advertised_jwks_uri_serves_the_key_set(string discoveryPath)
    {
        using var discovery = await GetDiscoveryDocumentAsync(discoveryPath);

        discovery.RootElement.TryGetProperty("jwks_uri", out var advertised).Should().BeTrue();
        var jwksUri = advertised.GetString()!;
        jwksUri.Should().EndWith("/.well-known/jwks.json");

        var response = await _client.GetAsync(new Uri(jwksUri).PathAndQuery);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var keySet = await response.Content.ReadFromJsonAsync<JsonWebKeySet>(CaseInsensitive);
        keySet!.Keys.Should().ContainSingle().Which.Alg.Should().Be("HS256");
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Discovery_document_spells_its_members_the_way_the_specs_do(
        string discoveryPath
    )
    {
        using var discovery = await GetDiscoveryDocumentAsync(discoveryPath);

        var memberNames = MemberNamesOf(discovery);

        memberNames.Should().Contain(SpecifiedMemberNames);
        memberNames
            .Should()
            .OnlyContain(
                name => name == name.ToLowerInvariant(),
                "discovery members are lower snake_case, so no camelCase name is recognisable"
            );
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Discovery_document_omits_the_metadata_it_does_not_advertise(
        string discoveryPath
    )
    {
        using var discovery = await GetDiscoveryDocumentAsync(discoveryPath);

        discovery
            .RootElement.EnumerateObject()
            .Where(property => property.Value.ValueKind == JsonValueKind.Null)
            .Select(property => property.Name)
            .Should()
            .BeEmpty("absent discovery metadata is omitted, never advertised as null");
    }

    [Fact]
    public async Task Openid_configuration_omits_the_endpoints_the_local_provider_lacks()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/openid-configuration"
        );

        var memberNames = MemberNamesOf(discovery);

        memberNames.Should().NotContain("end_session_endpoint");
        memberNames.Should().NotContain("userinfo_endpoint");
    }

    [Fact]
    public async Task Openid_configuration_names_no_claims()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/openid-configuration"
        );

        MemberNamesOf(discovery)
            .Should()
            .NotContain(
                "claims_supported",
                "it names the claims of an ID token or a UserInfo response, and the server issues neither"
            );
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Every_advertised_endpoint_is_routed(string discoveryPath)
    {
        using var discovery = await GetDiscoveryDocumentAsync(discoveryPath);

        var advertised = discovery
            .RootElement.EnumerateObject()
            .Where(member => member.Name.EndsWith("_endpoint") || member.Name.EndsWith("_uri"))
            .ToDictionary(member => member.Name, member => member.Value.GetString()!);
        advertised.Should().NotBeEmpty();

        // Read off the route table: an anonymous request to an unrouted path is answered 401,
        // the same as one to a routed path that needs a credential.
        var routes = _services
            .GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Select(endpoint => "/" + endpoint.RoutePattern.RawText!.Trim('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var (member, url) in advertised)
        {
            routes.Should().Contain(new Uri(url).AbsolutePath, "{0} names it", member);
        }
    }

    [Fact]
    public async Task Openid_configuration_carries_every_member_of_the_oauth_metadata()
    {
        using var siteClient = _multiSite.CreateClientOn($"{SiteSlug}.{BaseDomain}");

        foreach (var client in new[] { _client, siteClient })
        {
            using var openId = await GetDiscoveryDocumentAsync(
                client,
                "/.well-known/openid-configuration"
            );
            using var oauth = await GetDiscoveryDocumentAsync(
                client,
                "/.well-known/oauth-authorization-server"
            );

            var openIdMembers = openId.RootElement.EnumerateObject().ToDictionary(
                member => member.Name,
                member => member.Value.GetRawText()
            );

            foreach (var member in oauth.RootElement.EnumerateObject())
            {
                openIdMembers
                    .Should()
                    .Contain(
                        member.Name,
                        member.Value.GetRawText(),
                        "both documents describe one server, on {0}",
                        client.BaseAddress
                    );
            }
        }
    }

    [Fact]
    public async Task Token_endpoint_accepts_exactly_the_advertised_grant_types()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/openid-configuration"
        );
        var advertised = StringsOf(discovery, "grant_types_supported");
        var tokenEndpoint = new Uri(
            discovery.RootElement.GetProperty("token_endpoint").GetString()!
        ).PathAndQuery;

        var accepted = new List<string>();
        foreach (var grantType in RegisteredGrantTypes.Union(advertised))
        {
            using var request = new FormUrlEncodedContent(
                new Dictionary<string, string> { ["grant_type"] = grantType }
            );
            var response = await _client.PostAsync(tokenEndpoint, request);

            if (await OAuthErrorOf(response) != "unsupported_grant_type")
            {
                accepted.Add(grantType);
            }
        }

        advertised.Should().BeEquivalentTo(accepted);
    }

    [Fact]
    public async Task Authorization_endpoint_accepts_exactly_the_advertised_response_types()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/openid-configuration"
        );
        var advertised = StringsOf(discovery, "response_types_supported");

        var accepted = new List<string>();
        foreach (var responseType in RegisteredResponseTypes.Union(advertised))
        {
            var response = await AuthorizeAsync(
                discovery,
                $"response_type={Uri.EscapeDataString(responseType)}"
            );

            if (await OAuthErrorOf(response) != "unsupported_response_type")
            {
                accepted.Add(responseType);
            }
        }

        advertised.Should().BeEquivalentTo(accepted);
    }

    [Fact]
    public async Task Authorization_endpoint_accepts_exactly_the_advertised_challenge_methods()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/openid-configuration"
        );
        var advertised = StringsOf(discovery, "code_challenge_methods_supported");

        var accepted = new List<string>();
        foreach (var method in new[] { "plain", "S256" }.Union(advertised))
        {
            // The scope is checked after the challenge method, so a refused scope means the
            // method passed.
            var response = await AuthorizeAsync(
                discovery,
                $"response_type=code&code_challenge=challenge&code_challenge_method={method}"
            );

            if (await OAuthErrorOf(response) == "invalid_scope")
            {
                accepted.Add(method);
            }
        }

        advertised.Should().BeEquivalentTo(accepted);
    }

    [Fact]
    public async Task Advertised_scopes_are_the_ones_the_authorization_endpoint_accepts()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/openid-configuration"
        );

        StringsOf(discovery, "scopes_supported")
            .Should()
            .BeEquivalentTo(Scope.ValidRequestScopes);
    }

    [Theory]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/.well-known/oauth-authorization-server")]
    public async Task Discovery_advertises_the_one_response_mode_authorize_uses(string discoveryPath)
    {
        using var discovery = await GetDiscoveryDocumentAsync(discoveryPath);

        StringsOf(discovery, "response_modes_supported")
            .Should()
            .Equal(
                ["query"],
                "the code is returned in the query of the redirect URI; an absent member means query and fragment"
            );
    }

    [Fact]
    public async Task Oauth_metadata_omits_the_unadvertised_introspection_endpoint()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/oauth-authorization-server"
        );

        MemberNamesOf(discovery).Should().NotContain("introspection_endpoint");
    }

    [Fact]
    public void Populated_optional_metadata_survives_serialisation()
    {
        var openIdMembers = MemberNamesOf(
            new OpenIdConfiguration
            {
                DeviceAuthorizationEndpoint = "https://example.test/api/oauth/device",
                RevocationEndpoint = "https://example.test/api/oauth/revoke",
                UserinfoEndpoint = "https://example.test/auth/userinfo",
                RegistrationEndpoint = "https://example.test/api/oauth/register",
                EndSessionEndpoint = "https://example.test/api/oauth/logout",
                RevocationEndpointAuthMethodsSupported = ["none"],
                ClaimsSupported = ["sub"],
                ServiceDocumentation = "https://example.test/docs",
            }
        );

        openIdMembers
            .Should()
            .Contain(
                [
                    "device_authorization_endpoint",
                    "revocation_endpoint",
                    "userinfo_endpoint",
                    "registration_endpoint",
                    "end_session_endpoint",
                    "revocation_endpoint_auth_methods_supported",
                    "claims_supported",
                    "service_documentation",
                ]
            );

        var oauthMembers = MemberNamesOf(
            new OAuthAuthorizationServerMetadata
            {
                DeviceAuthorizationEndpoint = "https://example.test/api/oauth/device",
                RevocationEndpoint = "https://example.test/api/oauth/revoke",
                IntrospectionEndpoint = "https://example.test/api/oauth/introspect",
                RegistrationEndpoint = "https://example.test/api/oauth/register",
                RevocationEndpointAuthMethodsSupported = ["none"],
                ServiceDocumentation = "https://example.test/docs",
            }
        );

        oauthMembers
            .Should()
            .Contain(
                [
                    "device_authorization_endpoint",
                    "revocation_endpoint",
                    "introspection_endpoint",
                    "registration_endpoint",
                    "revocation_endpoint_auth_methods_supported",
                    "service_documentation",
                ]
            );
    }

    private static string[] MemberNamesOf(JsonDocument document) =>
        document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();

    private static string[] MemberNamesOf<T>(T model)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(model));

        return MemberNamesOf(document);
    }

    private static string[] StringsOf(JsonDocument document, string member) =>
        document
            .RootElement.GetProperty(member)
            .EnumerateArray()
            .Select(value => value.GetString()!)
            .ToArray();

    private static async Task<string?> OAuthErrorOf(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return body.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
    }

    /// <summary>
    /// Sends an authorization request that names no registered client and no valid scope, so it
    /// is refused at the first parameter the endpoint does not accept.
    /// </summary>
    private Task<HttpResponseMessage> AuthorizeAsync(JsonDocument discovery, string parameters)
    {
        var authorizationEndpoint = new Uri(
            discovery.RootElement.GetProperty("authorization_endpoint").GetString()!
        ).AbsolutePath;

        return _client.GetAsync(
            $"{authorizationEndpoint}?client_id=client&redirect_uri=https%3A%2F%2Fexample.test%2Fcallback"
                + $"&scope=not-a-scope&{parameters}"
        );
    }

    /// <summary>The origin of every endpoint the document advertises, by member name.</summary>
    private static Dictionary<string, string> AdvertisedOriginsOf(JsonDocument discovery)
    {
        var origins = discovery
            .RootElement.EnumerateObject()
            .Where(member => member.Name.EndsWith("_endpoint") || member.Name == "jwks_uri")
            .ToDictionary(
                member => member.Name,
                member => new Uri(member.Value.GetString()!).GetLeftPart(UriPartial.Authority)
            );

        origins
            .Should()
            .ContainKeys(
                "authorization_endpoint",
                "token_endpoint",
                "device_authorization_endpoint",
                "revocation_endpoint",
                "registration_endpoint",
                "jwks_uri"
            );

        return origins;
    }

    private Task<JsonDocument> GetDiscoveryDocumentAsync(string discoveryPath) =>
        GetDiscoveryDocumentAsync(_client, discoveryPath);

    private static async Task<JsonDocument> GetDiscoveryDocumentAsync(
        HttpClient client,
        string discoveryPath,
        string? forwardedHost = null
    )
    {
        using var response = await GetAsync(client, discoveryPath, forwardedHost);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> GetAsync(
        HttpClient client,
        string path,
        string? forwardedHost
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (forwardedHost is not null)
            request.Headers.Add("X-Forwarded-Host", forwardedHost);

        return await client.SendAsync(request);
    }
}
