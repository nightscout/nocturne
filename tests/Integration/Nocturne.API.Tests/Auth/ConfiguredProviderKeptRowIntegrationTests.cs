using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Relay;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// A configured provider whose stored row has another id (the slashed hash an older build synced, or
/// an id the admin UI gave it) keeps that row after the startup sync, so the provider the service
/// serves must carry the row's id: a sign-in or a link that passes it satisfies the foreign key from
/// <c>subject_oidc_identities</c> to <c>oidc_providers</c>.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class ConfiguredProviderKeptRowIntegrationTests : ApiIntegrationTestBase
{
    private readonly string _issuer = $"https://kept-{Guid.NewGuid():N}.example";

    public ConfiguredProviderKeptRowIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task DisposeAsync()
    {
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.ExecuteAsync("""
                CREATE TEMP TABLE kept_subjects AS
                    SELECT subject_id FROM subject_oidc_identities WHERE issuer = @issuer;
                DELETE FROM subject_oidc_identities WHERE issuer = @issuer;
                DELETE FROM subjects WHERE id IN (SELECT subject_id FROM kept_subjects);
                DELETE FROM oidc_providers WHERE issuer_url LIKE @like;
                """,
                ("issuer", _issuer), ("like", $"%{_issuer}%"));
        }

        await base.DisposeAsync();
    }

    public static TheoryData<string> StoredRows() => new()
    {
        { "slashed hash of an older build" },
        { "id from the admin UI" },
    };

    private async Task<Guid> StoreRowAsync(string kind)
    {
        var fromAdminUi = kind == "id from the admin UI";
        var id = fromAdminUi ? Guid.CreateVersion7() : OldSlashedHash(_issuer + "/");
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("""
            INSERT INTO oidc_providers (id, name, issuer_url, client_id, is_enabled, display_order, scopes, claim_mappings, default_roles, created_at, updated_at)
            VALUES (@id, 'Kept IdP', @issuer, 'nocturne', true, 0, '["openid"]'::jsonb, '{}'::jsonb, '[]'::jsonb, now(), now());
            """,
            ("id", id), ("issuer", fromAdminUi ? _issuer : _issuer + "/"));
        return id;
    }

    private static Guid OldSlashedHash(string slashedIssuer)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes("nocturne-oidc-provider:" + slashedIssuer));
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private async Task<(OidcProviderService Service, OidcProvider Served)> SyncAndServeAsync(IServiceScope scope)
    {
        var options = Options.Create(new OidcOptions
        {
            Providers = [new OidcProviderConfig { Name = "Kept IdP", IssuerUrl = _issuer, ClientId = "nocturne" }],
        });
        var repository = scope.ServiceProvider.GetRequiredService<IOidcProviderRepository>();
        var ids = new ConfiguredOidcProviderIds();
        var startup = new ServiceCollection()
            .AddLogging()
            .AddSingleton(options)
            .AddSingleton(repository)
            .AddSingleton(ids)
            .BuildServiceProvider();

        await OidcProviderService.SyncConfigProvidersAsync(startup);

        var service = new OidcProviderService(
            repository, Mock.Of<IHttpClientFactory>(), NullLogger<OidcProviderService>.Instance,
            new EphemeralDataProtectionProvider(), options, ids, Mock.Of<IRelaySignIn>());
        var served = (await service.GetEnabledProvidersAsync()).Single();
        return (service, served);
    }

    [Theory]
    [MemberData(nameof(StoredRows))]
    public async Task A_first_sign_in_and_a_link_through_the_served_provider_use_the_kept_rows_id(string kind)
    {
        var keptId = await StoreRowAsync(kind);
        using var scope = Fixture.Services.CreateScope();

        var (service, served) = await SyncAndServeAsync(scope);

        served.Id.Should().Be(keptId);
        served.Id.Should().NotBe(OidcProviderService.CreateDeterministicGuid(_issuer));
        (await service.GetProviderByIdAsync(keptId))!.Id.Should().Be(keptId);
        (await service.GetDiscoveryDocumentAsync(OidcProviderService.CreateDeterministicGuid(_issuer))).Should().BeNull();

        var subjects = scope.ServiceProvider.GetRequiredService<ISubjectService>();
        var first = await subjects.FindOrCreateFromOidcAsync(served.Id, "first-sign-in", served.IssuerUrl, name: "First");
        var second = await subjects.FindOrCreateFromOidcAsync(served.Id, "second-sign-in", served.IssuerUrl, name: "Second");
        var (outcome, _) = await subjects.AttachOidcIdentityAsync(
            second.Id, served.Id, "attached", served.IssuerUrl, email: null, emailVerified: false);

        outcome.Should().Be(OidcLinkOutcome.Created);
        (await ProviderIdsOfLinksAsync()).Should().OnlyContain(id => id == keptId).And.HaveCount(3);
        (await SubjectOfAsync("first-sign-in")).Should().Be(first.Id);
    }

    private async Task<List<Guid>> ProviderIdsOfLinksAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var ids = new List<Guid>();
        await using var command = conn.CreateCommand();
        command.CommandText = "SELECT provider_id FROM subject_oidc_identities WHERE issuer = @issuer;";
        command.Parameters.AddWithValue("issuer", _issuer);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            ids.Add(reader.GetGuid(0));
        return ids;
    }

    private async Task<Guid> SubjectOfAsync(string externalId)
    {
        await using var conn = await OpenPostgresAsync();
        return await conn.ScalarAsync<Guid>(
            "SELECT subject_id FROM subject_oidc_identities WHERE issuer = @issuer AND oidc_subject_id = @sub;",
            ("issuer", _issuer), ("sub", externalId));
    }
}
