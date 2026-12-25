using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Auth;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// Nocturne Relay is one provider that fronts several upstream providers, each of which gives the
/// person a separate pairwise subject. A member who linked one upstream account through the relay
/// links another through it, and both stay attached to that member.
/// </summary>
/// <remarks>
/// As in <see cref="OidcLinkLeftoverIntegrationTests"/>, the provider redirect, the code exchange and
/// the controller callback are not driven: each link calls
/// <see cref="OidcAuthService.AttachVerifiedIdentityAsync"/> with the state and claims the callback
/// passes it, against Postgres under the app role.
/// </remarks>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class OidcRelaySecondLinkIntegrationTests : ApiIntegrationTestBase
{
    private readonly string _issuer = $"https://relay-second-link-{Guid.NewGuid():N}.example";
    private Guid _providerId;
    private Guid _passkeyId;
    private string _clientId = "";

    public OidcRelaySecondLinkIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        _providerId = Guid.CreateVersion7();
        _passkeyId = Guid.CreateVersion7();
        _clientId = $"client-{_providerId:N}";
        await using var conn = await OpenPostgresAsync();
        // An owner holds a passkey before linking the relay (RelayPasskeyStanding.LinkNeedsPasskey).
        await conn.ExecuteAsync("""
            INSERT INTO oidc_providers (id, name, issuer_url, client_id, provider_type, is_enabled, display_order, scopes, claim_mappings, default_roles, created_at, updated_at)
            VALUES (@provider, 'Nocturne Relay', @issuer, @client, @type, true, 0, '["openid"]'::jsonb, '{}'::jsonb, '[]'::jsonb, now(), now());
            INSERT INTO passkey_credentials (id, subject_id, credential_id, public_key, sign_count, transports, created_at)
            VALUES (@passkey, @owner, @credential, @credential, 0, '{}', now());
            """,
            ("provider", _providerId), ("issuer", _issuer), ("client", _clientId),
            ("type", OidcProvider.NocturneRelayType), ("passkey", _passkeyId),
            ("owner", Fixture.OwnerSubjectId), ("credential", Guid.NewGuid().ToByteArray()));
    }

    public override async Task DisposeAsync()
    {
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.ExecuteAsync("""
                DELETE FROM subject_oidc_identities WHERE provider_id = @provider;
                DELETE FROM oidc_providers WHERE id = @provider;
                DELETE FROM passkey_credentials WHERE id = @passkey;
                """,
                ("provider", _providerId), ("passkey", _passkeyId));
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_member_links_a_second_upstream_account_through_the_relay_and_keeps_the_first()
    {
        var first = await LinkAsync("pairwise-github", "github");
        var second = await LinkAsync("pairwise-discord", "discord");

        first.Success.Should().BeTrue(first.ErrorDescription);
        first.Added.Should().BeTrue();
        second.Success.Should().BeTrue(second.ErrorDescription);
        second.Added.Should().BeTrue();
        (second.IdentityId == first.IdentityId).Should().BeFalse();

        await using var conn = await OpenPostgresAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT subject_id, upstream_provider, client_id FROM subject_oidc_identities
            WHERE provider_id = @provider ORDER BY upstream_provider
            """, conn);
        cmd.Parameters.AddWithValue("provider", _providerId);
        var rows = new List<(Guid Subject, string? Upstream, string? Client)>();
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                rows.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        rows.Should().Equal(
            (Fixture.OwnerSubjectId, "discord", _clientId),
            (Fixture.OwnerSubjectId, "github", _clientId));
    }

    private async Task<OidcLinkResult> LinkAsync(string pairwiseSubject, string upstream)
    {
        using var scope = Fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
            new TenantContext(Fixture.TenantId, "link", "Link", true, false));
        var service = (OidcAuthService)scope.ServiceProvider.GetRequiredService<IOidcAuthService>();

        // The relay serves as a provider only while this instance is connected to it, which these
        // tests do not set up, so the provider is built from the row inserted above.
        var provider = new OidcProvider
        {
            Id = _providerId,
            Name = "Nocturne Relay",
            IssuerUrl = _issuer,
            ClientId = _clientId,
            IsEnabled = true,
            IsNocturneRelay = true,
        };

        return await service.AttachVerifiedIdentityAsync(
            new OidcAuthService.OidcStateData
            {
                Intent = OidcAuthService.LinkIntent,
                ProviderId = _providerId,
                ReturnUrl = "/settings/account",
                Nonce = "nonce",
                SubjectId = Fixture.OwnerSubjectId,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            },
            provider,
            new OidcAuthService.OidcIdTokenClaims { Sub = pairwiseSubject, Name = pairwiseSubject, Idp = upstream },
            Fixture.OwnerSubjectId);
    }
}
