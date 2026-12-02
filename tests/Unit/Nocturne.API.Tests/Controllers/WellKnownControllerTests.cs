using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Nocturne.API.Controllers;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Infrastructure;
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

    private readonly HttpClient _client;
    private readonly SingleSiteFactory _singleSite;
    private readonly MultiSiteFactory _multiSite;

    public WellKnownControllerTests(
        AuthenticationTestFactory factory,
        SingleSiteFactory singleSite,
        MultiSiteFactory multiSite
    )
    {
        _client = factory.CreateClient();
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

        memberNames.Should().NotContain("registration_endpoint");
        memberNames.Should().NotContain("end_session_endpoint");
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
    public async Task Oauth_metadata_still_advertises_the_endpoints_it_does_serve()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/oauth-authorization-server"
        );

        MemberNamesOf(discovery)
            .Should()
            .Contain(
                ["device_authorization_endpoint", "revocation_endpoint", "registration_endpoint"]
            );
    }

    [Fact]
    public async Task Openid_configuration_still_advertises_its_userinfo_endpoint()
    {
        using var discovery = await GetDiscoveryDocumentAsync(
            "/.well-known/openid-configuration"
        );

        MemberNamesOf(discovery).Should().Contain("userinfo_endpoint");
    }

    [Fact]
    public void Populated_optional_metadata_survives_serialisation()
    {
        var openIdMembers = MemberNamesOf(
            new OpenIdConfiguration
            {
                UserinfoEndpoint = "https://example.test/auth/userinfo",
                RegistrationEndpoint = "https://example.test/api/oauth/register",
                EndSessionEndpoint = "https://example.test/api/oauth/logout",
                ServiceDocumentation = "https://example.test/docs",
            }
        );

        openIdMembers
            .Should()
            .Contain(
                [
                    "userinfo_endpoint",
                    "registration_endpoint",
                    "end_session_endpoint",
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

        origins.Should().ContainKeys("authorization_endpoint", "token_endpoint", "jwks_uri");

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
