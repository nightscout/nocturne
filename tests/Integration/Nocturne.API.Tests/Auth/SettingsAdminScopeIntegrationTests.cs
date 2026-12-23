using System.Net;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// Listing the v3 settings collection over HTTP needs <c>settings.admin</c>: a Caretaker, a Clinician
/// and a Nightscout <c>readable</c> token are refused the search with 403 and still read a document by
/// its identifier, while an Admin and a token holding only <c>api:settings:admin</c> list it.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class SettingsAdminScopeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Search = "/api/v3/settings";
    private const string PairingKey = "aaps_clientcontrol_key_integration";

    public static TheoryData<string> NonAdminRoles => new(RoleSeeds.Caretaker, RoleSeeds.Clinician, RoleSeeds.Follower);

    [Theory]
    [MemberData(nameof(NonAdminRoles))]
    public async Task A_role_without_settings_admin_is_refused_the_search_and_reads_by_id(string role)
    {
        await StorePairingKeyAsync();
        using var member = await MemberClientAsync($"Settings {role}", RoleSeeds.Permissions[role]);

        (await member.GetAsync(Search)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await member.GetAsync($"{Search}/{PairingKey}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_readable_token_is_refused_the_search_and_reads_by_id()
    {
        await StorePairingKeyAsync();
        using var token = await TokenClientAsync("Settings Readable", ScopeTranslator.FromPermissions(["readable"]));

        (await token.GetAsync(Search)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await token.GetAsync($"{Search}/{PairingKey}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_admin_lists_the_pairing_key()
    {
        await StorePairingKeyAsync();
        using var admin = await MemberClientAsync("Settings Admin", RoleSeeds.Permissions[RoleSeeds.Admin]);

        (await ListedKeysAsync(admin)).Should().Contain(PairingKey);
    }

    [Fact]
    public async Task A_token_holding_only_the_settings_admin_verb_lists_the_pairing_key()
    {
        await StorePairingKeyAsync();
        using var token = await TokenClientAsync(
            "Settings Admin Token", ScopeTranslator.FromPermissions(["api:settings:admin"]));

        (await ListedKeysAsync(token)).Should().Contain(PairingKey);
    }

    private async Task StorePairingKeyAsync()
    {
        using var owner = await MemberClientAsync("Settings Owner", [Scope.FullAccess]);
        var stored = await owner.PutAsJsonAsync(
            $"{Search}/{PairingKey}",
            new { date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), value = "secret" });
        stored.IsSuccessStatusCode.Should().BeTrue(await stored.Content.ReadAsStringAsync());
    }

    private static async Task<List<string?>> ListedKeysAsync(HttpClient client)
    {
        var response = await client.GetAsync($"{Search}?limit=100");
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return [.. body.GetProperty("result").EnumerateArray()
            .Select(document => document.TryGetProperty("key", out var key) ? key.GetString() : null)];
    }

    private async Task<HttpClient> MemberClientAsync(string name, IReadOnlyCollection<string> permissions)
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, name, [.. permissions]);
        return AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
    }

    /// <summary>A full-access member's token whose grant carries <paramref name="scopes"/>, as an imported Nightscout token does.</summary>
    private async Task<HttpClient> TokenClientAsync(string name, IReadOnlySet<string> scopes)
    {
        await using var conn = await OpenPostgresAsync();
        var (subject, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name);
        await using (var transaction = await conn.BeginTransactionAsync())
        {
            await conn.PinTenantAsync(Fixture.TenantId, local: true);
            await conn.ExecuteAsync(
                "UPDATE oauth_grants SET scopes = @scopes WHERE subject_id = @subject;",
                ("scopes", scopes.ToArray()), ("subject", subject));
            await transaction.CommitAsync();
        }

        return AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
    }
}
