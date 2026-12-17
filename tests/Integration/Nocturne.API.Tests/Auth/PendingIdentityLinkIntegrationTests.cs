using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// An identity offered to an account, over the real pipeline: holding the offer's cookie is not
/// enough to add it, whoever the request comes from. The account's own session is asked, and its
/// answer is the only thing that stores or ends the identity.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class PendingIdentityLinkIntegrationTests : ApiIntegrationTestBase
{
    private const string Route = "/api/auth/oidc/pending-link";
    private const string CookieName = "__Host-Nocturne.PendingIdentityLink";

    private readonly string _suffix = Guid.NewGuid().ToString("N");
    private Guid _tenantId;
    private Guid _memberId;
    private Guid _providerId;

    public PendingIdentityLinkIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private string Issuer => $"https://offer-{_suffix}.example";
    private string Address => $"offered-{_suffix}@example.test";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await using var conn = await OpenPostgresAsync();
        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        (_memberId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "Offered Member");
        _providerId = Guid.CreateVersion7();
        await conn.ExecuteAsync("""
            UPDATE subjects SET email = @email, email_confirmed_at = now() WHERE id = @subject;
            INSERT INTO oidc_providers (id, name, issuer_url, client_id, is_enabled, trust_email_for_account_matching, display_order, scopes, claim_mappings, default_roles, created_at, updated_at)
            VALUES (@provider, 'Offer IdP', @issuer, 'nocturne', true, true, 0, '["openid"]'::jsonb, '{}'::jsonb, '[]'::jsonb, now(), now());
            """,
            ("email", Address), ("subject", _memberId), ("provider", _providerId), ("issuer", Issuer));
    }

    public override async Task DisposeAsync()
    {
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.ExecuteAsync("""
                DELETE FROM subject_oidc_identities WHERE provider_id = @provider;
                DELETE FROM oidc_providers WHERE id = @provider;
                """, ("provider", _providerId));
        }

        await base.DisposeAsync();
    }

    private async Task<string> OfferAsync()
    {
        using var scope = Fixture.Services.CreateScope();
        var provider = await scope.ServiceProvider.GetRequiredService<IOidcProviderService>().GetProviderByIdAsync(_providerId);
        var offer = await scope.ServiceProvider.GetRequiredService<PendingIdentityLinkService>().OfferAsync(
            provider!, new ProvedIdentity("offered-42", Address, EmailVerified: true, AccountName: new OidcAccountName("octocat", null)), _tenantId);
        offer.Should().NotBeNull();
        return offer!.Token;
    }

    private async Task<HttpClient> SignedInAsync(Guid subjectId, Guid? loginCode = null)
    {
        using var scope = Fixture.Services.CreateScope();
        var session = await scope.ServiceProvider.GetRequiredService<ISessionService>().IssueSessionAsync(
            subjectId, new SessionContext(DeviceDescription: "integration-test", LoginCodeId: loginCode));
        return AuthTestHelpers.CreateBearerClient(Fixture, session.AccessToken);
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpMethod method, string path, string token, object? body = null, string? fetchSite = null,
        string? origin = null)
    {
        using var request = new HttpRequestMessage(method, Route + path);
        request.Headers.Add("Cookie", $"{CookieName}={token}");
        if (fetchSite is not null)
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-Host", $"{client.BaseAddress!.Host}:8443");
        }
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private static async Task<JsonNode?> ReadOfferAsync(HttpClient client, string token)
    {
        using var response = await SendAsync(client, HttpMethod.Get, "", token);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["offer"];
    }

    private async Task<(int Identities, int Offers)> StoredAsync()
    {
        await using var conn = await OpenPostgresAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT (SELECT count(*) FROM subject_oidc_identities
                    WHERE provider_id = @provider AND subject_id = @subject AND login_name = 'octocat')::int,
                   (SELECT count(*) FROM pending_identity_links WHERE provider_id = @provider)::int;
            """;
        command.Parameters.AddWithValue("provider", _providerId);
        command.Parameters.AddWithValue("subject", _memberId);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    [Fact]
    public async Task The_accounts_own_session_is_asked_and_its_answer_adds_the_identity()
    {
        var token = await OfferAsync();
        using var member = await SignedInAsync(_memberId);

        var offer = await ReadOfferAsync(member, token);
        offer!["providerName"]!.GetValue<string>().Should().Be("Offer IdP");
        offer["question"]!["loginName"]!.GetValue<string>().Should().Be("octocat");
        (await StoredAsync()).Should().Be((0, 1), "asking stores nothing");

        using var added = await SendAsync(
            member, HttpMethod.Post, "/add", token, new { offerId = offer["question"]!["offerId"]!.GetValue<Guid>() });

        added.StatusCode.Should().Be(HttpStatusCode.NoContent);
        added.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith($"{CookieName}=;", StringComparison.Ordinal));
        (await StoredAsync()).Should().Be((1, 0));
    }

    [Fact]
    public async Task An_answer_names_the_origin_the_browser_reached_through_the_proxy()
    {
        var token = await OfferAsync();
        using var member = await SignedInAsync(_memberId);
        var answer = new { offerId = (await ReadOfferAsync(member, token))!["question"]!["offerId"]!.GetValue<Guid>() };
        var host = member.BaseAddress!.Host;

        foreach (var other in new[] { $"https://{host}", $"http://{host}:8443", "https://elsewhere.example:8443" })
        {
            using var refused = await SendAsync(member, HttpMethod.Post, "/add", token, answer, origin: other);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, other);
        }

        using var added = await SendAsync(
            member, HttpMethod.Post, "/add", token, answer, fetchSite: "same-origin", origin: $"https://{host}:8443");
        added.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Declining_ends_the_offer_and_stores_nothing()
    {
        var token = await OfferAsync();
        using var member = await SignedInAsync(_memberId);
        var offerId = (await ReadOfferAsync(member, token))!["question"]!["offerId"]!.GetValue<Guid>();

        using var declined = await SendAsync(member, HttpMethod.Post, "/decline", token, new { offerId });

        declined.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await StoredAsync()).Should().Be((0, 0));
    }

    [Fact]
    public async Task No_other_holder_of_the_cookie_can_add_it()
    {
        var token = await OfferAsync();
        using var member = await SignedInAsync(_memberId);
        var answer = new { offerId = (await ReadOfferAsync(member, token))!["question"]!["offerId"]!.GetValue<Guid>() };

        (await ReadOfferAsync(ApiClient, token))!["question"].Should().BeNull("nobody has signed in");
        using (var anonymous = await SendAsync(ApiClient, HttpMethod.Post, "/add", token, answer))
            anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using (var handedOff = await SignedInAsync(_memberId, loginCode: Guid.CreateVersion7()))
        {
            (await ReadOfferAsync(handedOff, token))!["question"].Should().BeNull();
            using var refused = await SendAsync(handedOff, HttpMethod.Post, "/add", token, answer);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using (var other = await SignedInAsync(await SeedOtherMemberAsync()))
        {
            (await ReadOfferAsync(other, token)).Should().BeNull();
            using var refused = await SendAsync(other, HttpMethod.Post, "/add", token, answer);
            refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var fromAnotherHost = await SendAsync(member, HttpMethod.Post, "/add", token, answer, fetchSite: "same-site"))
            fromAnotherHost.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await StoredAsync()).Should().Be((0, 1));
    }

    private async Task<Guid> SeedOtherMemberAsync()
    {
        await using var conn = await OpenPostgresAsync();
        return (await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "Other Member")).Item1;
    }
}
