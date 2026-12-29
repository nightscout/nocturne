using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// AAPS's "Authorized clients": the requests its <c>ClientTokens</c> sends when the master phone makes the QR code of
/// a client phone, on an instance with two tenants, and what the client phone then does with the token of the code.
/// AAPS shows any 401 or 403 among them as "not an admin token".
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class AapsClientTokenIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Roles = "/api/v2/authorization/roles";
    private const string Subjects = "/api/v2/authorization/subjects";
    private const string Entries = "/api/v3/entries?limit=1";
    private const string ClientRole = "aaps-client";
    private const string ClientSubject = "aaps-Tablet";

    /// <summary><c>ClientTokens.ROLE_PERMISSIONS</c> of AAPS.</summary>
    private static readonly string[] ClientPermissions =
        ["*:*:read", "api:settings:admin", "api:settings:create", "api:settings:update", "notifications:*:ack"];

    /// <summary>
    /// What <c>AapsClientSetupCode.svelte</c> puts in the token of its QR code, with the switch for commands off and on.
    /// </summary>
    private static readonly string[] FollowerScopes = [Scope.HealthRead];
    private static readonly string[] CommandScopes = [Scope.HealthRead, Scope.TherapyReadWrite, Scope.SettingsAdmin];

    /// <summary>
    /// What <c>UploaderSetupDialog.svelte</c> puts in the token of the main AAPS phone, with the switch for commands off
    /// and on.
    /// </summary>
    private static readonly string[] MainPhoneScopes = [Scope.HealthReadWrite];
    private static readonly string[] MainPhoneCommandScopes = [Scope.HealthReadWrite, Scope.SettingsAdmin];

    private const string Settings = "/api/v3/settings";
    private const string Offer = "aaps_clientcontrol_offer_tablet";
    private const string Hello = "aaps_clientcontrol_hello_tablet";

    public enum Master
    {
        NocturneKey,
        NightscoutToken,
    }

    [Theory]
    [InlineData(Master.NocturneKey)]
    [InlineData(Master.NightscoutToken)]
    public async Task A_master_with_full_access_makes_the_token_of_a_client_and_the_client_uses_it(Master master)
    {
        await using var tenants = await TwoTenantsAsync();
        var token = await FullAccessTokenAsync(tenants.SlugA);
        if (master == Master.NightscoutToken)
        {
            using var maker = Bearer(tenants.SlugA, token);
            token = Text(await SendAsync(maker.PostAsJsonAsync(Subjects, new { name = "master", roles = new[] { "admin" } })), "accessToken");
        }

        using var phone = await SignInAsync(tenants.SlugA, token);
        var clientToken = await MakeClientTokenAsync(phone);

        clientToken.Should().MatchRegex("^aapstablet-[0-9a-f]{16}$");
        using var client = await SignInAsync(tenants.SlugA, clientToken);
        var permissions = (await SendAsync(client.GetAsync("/api/v3/status")))["result"]!["apiPermissions"]!;
        permissions["settings"]!.GetValue<string>().Should().Contain("c").And.Contain("r").And.Contain("u");

        const string command = "/api/v3/settings/aaps_clientcontrol_cmd_tablet";
        await SendAsync(client.PutAsJsonAsync(command, new { date = Now, app = "AAPS", envelope = "hello" }));
        (await SendAsync(phone.GetAsync(command)))["result"]!["envelope"]!.GetValue<string>().Should().Be("hello");
        await SendAsync(client.GetAsync("/api/v3/settings?limit=100"));
        await SendAsync(client.GetAsync(Entries));

        (await client.PostAsJsonAsync("/api/v3/entries", new { date = Now, app = "AAPS", type = "sgv", sgv = 100, device = "test" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "a client reads the glucose and does not write it");
        await IsRefusedTokensAsync(client);

        (await MakeClientTokenAsync(phone)).Should().Be(clientToken, "a second code of the same client carries its token");
    }

    /// <summary>What the AAPS setup of Nocturne gives, with client control, and every other permission but full access.</summary>
    [Theory]
    [InlineData(Scope.HealthReadWrite, Scope.SettingsAdmin)]
    [InlineData(null)]
    public async Task A_master_without_full_access_is_refused_and_makes_no_token(params string[]? scopes)
    {
        await using var tenants = await TwoTenantsAsync();
        using var limited = await SignInAsync(tenants.SlugA, await TokenAsync(tenants.SlugA, scopes ?? [.. Scope.AllScopes]));

        await IsRefusedTokensAsync(limited);

        using var owner = Bearer(tenants.SlugA, await FullAccessTokenAsync(tenants.SlugA));
        (await SendAsync(owner.GetAsync(Subjects))).AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task A_token_makes_and_opens_nothing_on_another_tenant()
    {
        await using var tenants = await TwoTenantsAsync();
        var token = await FullAccessTokenAsync(tenants.SlugA);
        using var phone = await SignInAsync(tenants.SlugA, token);
        var clientToken = await MakeClientTokenAsync(phone);
        var jwt = phone.DefaultRequestHeaders.Authorization!.Parameter!;

        foreach (var foreign in new[] { token, jwt, clientToken })
        {
            using var other = Bearer(tenants.SlugB, foreign);
            (await other.GetAsync(Entries)).StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
            await IsRefusedTokensAsync(other);
            (await other.GetAsync($"/api/v2/authorization/request/{foreign}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var ownerB = Bearer(tenants.SlugB, tenants.OwnerTokenB);
        (await SendAsync(ownerB.GetAsync(Subjects))).AsArray().Should().BeEmpty();
    }

    /// <summary>
    /// The requests of <c>PairingOfferFetcher</c>, <c>ClientControlPublisher</c> and <c>ClientControlRoundTrip</c>, and
    /// the read the bridge admits a <c>/storage</c> socket to the live settings with (<c>probeAccessToken</c>).
    /// </summary>
    [Fact]
    public async Task The_token_of_the_Nocturne_QR_code_pairs_with_the_PIN()
    {
        await using var tenants = await TwoTenantsAsync();
        using var master = await SignInAsync(tenants.SlugA, await TokenAsync(tenants.SlugA, MainPhoneCommandScopes));
        await PutAsync(master, Offer, new { offer = new { wrappedB64 = "c2VjcmV0" } });
        var token = await TokenAsync(tenants.SlugA, CommandScopes);
        using var client = await SignInAsync(tenants.SlugA, token);

        // AAPS asks for each settings right on its own, at a path Nocturne does not serve, unless all six read "crud",
        // which Nocturne answers to every token.
        var permissions = (await SendAsync(client.GetAsync("/api/v3/status")))["result"]!["apiPermissions"]!;
        foreach (var collection in new[] { "devicestatus", "entries", "food", "profile", "settings", "treatments" })
            permissions[collection]!.GetValue<string>().Should().Be("crud", collection);

        var listed = (await SendAsync(client.GetAsync($"{Settings}?limit=500")))["result"]!.AsArray();
        listed.Single(doc => Text(doc!, "identifier") == Offer)!["offer"]!["wrappedB64"]!.GetValue<string>().Should().Be("c2VjcmV0");

        await PutAsync(client, Hello, new { envelope = new { type = "hello" } });
        (await SendAsync(master.GetAsync($"{Settings}/{Hello}")))["result"]!["envelope"]!["type"]!.GetValue<string>().Should().Be("hello");

        await IsAdmittedToLiveSettingsAsync(tenants.SlugA, token);

        const string ack = "aaps_clientcontrol_ack_tablet";
        await PutAsync(master, ack, new { ack = new { counter = 1 } });
        await SendAsync(client.GetAsync($"{Settings}/{ack}"));

        await IsRefusedTokensAsync(client);
    }

    [Fact]
    public async Task The_token_of_the_Nocturne_QR_code_without_commands_cannot_list_or_write_settings()
    {
        await using var tenants = await TwoTenantsAsync();
        using var master = await SignInAsync(tenants.SlugA, await TokenAsync(tenants.SlugA, MainPhoneCommandScopes));
        await PutAsync(master, Offer, new { offer = new { wrappedB64 = "c2VjcmV0" } });
        using var client = await SignInAsync(tenants.SlugA, await TokenAsync(tenants.SlugA, FollowerScopes));

        await SendAsync(client.GetAsync(Entries));
        (await client.GetAsync($"{Settings}?limit=500")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PutAsJsonAsync($"{Settings}/{Hello}", new { date = 1, app = "AAPS" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    /// <summary>The main phone gets a command only from the live settings; it never asks for one.</summary>
    [Fact]
    public async Task The_token_of_the_main_phone_gets_commands_only_with_the_choice_on()
    {
        await using var tenants = await TwoTenantsAsync();

        await IsAdmittedToLiveSettingsAsync(tenants.SlugA, await TokenAsync(tenants.SlugA, MainPhoneCommandScopes));

        using var without = Bearer(tenants.SlugA, await TokenAsync(tenants.SlugA, MainPhoneScopes));
        (await without.GetAsync($"{Settings}?limit=1")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task IsAdmittedToLiveSettingsAsync(string slug, string token)
    {
        using var socket = Bearer(slug, token);
        var admitted = await socket.GetAsync($"{Settings}?limit=1");
        admitted.StatusCode.Should().Be(HttpStatusCode.OK);
        admitted.Headers.Contains(ServiceNames.Headers.HistoryClamped).Should().BeFalse("the bridge refuses a limited reader");
    }

    /// <summary>Writes a settings document as AAPS does, whose <c>date</c> is a constant.</summary>
    private static Task<JsonNode> PutAsync(HttpClient phone, string identifier, object content)
    {
        var doc = JsonSerializer.SerializeToNode(content)!.AsObject();
        doc["date"] = 946_684_800_001;
        doc["utcOffset"] = 0;
        doc["app"] = "AAPS";
        doc["schemaVersion"] = 1;
        return SendAsync(phone.PutAsJsonAsync($"{Settings}/{identifier}", doc));
    }

    /// <summary>The requests of <c>ClientTokens.tokenFor</c>, in its order and with its bodies.</summary>
    private static async Task<string> MakeClientTokenAsync(HttpClient phone)
    {
        var stored = (await SendAsync(phone.GetAsync(Roles))).AsArray()
            .Where(role => Text(role!, "name") == ClientRole && role!["_id"] is not null).ToList();
        if (stored.Count == 0)
            await SendAsync(phone.PostAsJsonAsync(Roles, new { name = ClientRole, permissions = ClientPermissions, notes = "Made by AAPS" }));
        foreach (var role in stored.Where(role => !Texts(role!, "permissions").Order().SequenceEqual(ClientPermissions.Order())))
            await SendAsync(phone.PutAsJsonAsync(Roles, new { _id = Text(role!, "_id"), name = ClientRole, permissions = ClientPermissions }));

        if (await ListedAsync(phone, subject => Text(subject, "name") == ClientSubject) is { } existing)
            return existing;

        var created = await SendAsync(phone.PostAsJsonAsync(
            Subjects, new { name = ClientSubject, roles = new[] { ClientRole }, notes = "Made by AAPS for a client phone." }));
        return (await ListedAsync(phone, subject => Text(subject, "_id") == Text(created, "_id")))!;
    }

    /// <summary>The token of the one subject <paramref name="match"/> finds, which AAPS takes only with the client role alone.</summary>
    private static async Task<string?> ListedAsync(HttpClient phone, Func<JsonNode, bool> match)
    {
        var subject = (await SendAsync(phone.GetAsync(Subjects))).AsArray().SingleOrDefault(s => match(s!));
        if (subject is null)
            return null;
        Texts(subject, "roles").Should().Equal(ClientRole);
        return Text(subject, "accessToken");
    }

    private static async Task IsRefusedTokensAsync(HttpClient caller)
    {
        HttpResponseMessage[] answers =
        [
            await caller.GetAsync(Roles),
            await caller.GetAsync(Subjects),
            await caller.PostAsJsonAsync(Roles, new { name = $"{ClientRole}-2", permissions = ClientPermissions }),
            await caller.PostAsJsonAsync(Subjects, new { name = ClientSubject, roles = new[] { ClientRole } }),
            await caller.PostAsJsonAsync(Subjects, new { name = "more", roles = new[] { "admin" } }),
        ];
        answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Unauthorized || a.StatusCode == HttpStatusCode.Forbidden);
    }

    /// <summary>Exchanges a token for the login AAPS sends with each request.</summary>
    private async Task<HttpClient> SignInAsync(string slug, string token)
    {
        using var anonymous = AuthTestHelpers.CreateTenantClient(Fixture, slug, BaseDomain);
        return Bearer(slug, Text(await SendAsync(anonymous.GetAsync($"/api/v2/authorization/request/{token}")), "token"));
    }

    private Task<string> FullAccessTokenAsync(string slug) => TokenAsync(slug, [Scope.FullAccess]);

    private async Task<string> TokenAsync(string slug, string[] scopes)
    {
        await using var conn = await OpenPostgresAsync();
        var (owner, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "AAPS Owner");
        using var session = Bearer(slug, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, owner));
        return Text(await SendAsync(session.PostAsJsonAsync("/api/auth/direct-grants", new { label = "AAPS", scopes })), "token");
    }

    private HttpClient Bearer(string slug, string token) =>
        AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, BaseDomain, token);

    private string BaseDomain => AuthTestHelpers.GetBaseDomain(ApiClient);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static async Task<JsonNode> SendAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath} answered {(int)response.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    private static string Text(JsonNode node, string field) => node[field]!.GetValue<string>();

    private static string[] Texts(JsonNode node, string field) =>
        [.. node[field]!.AsArray().Select(value => value!.GetValue<string>())];

    private async Task<Tenants> TwoTenantsAsync()
    {
        var conn = await OpenPostgresAsync();
        var slugA = await conn.ScalarAsync<string>("SELECT slug FROM tenants WHERE id = @id;", ("id", Fixture.TenantId));
        var slugB = $"aaps-b-{Guid.NewGuid():N}"[..20];
        var tenantB = await AuthTestHelpers.SeedTenantAsync(Fixture, slugB, "AAPS B");
        // A tenant with no owner answers 503 to everyone, which would hide a token that crosses over.
        var (_, ownerTokenB) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantB, "AAPS B Owner");
        return new Tenants(conn, slugA, slugB, tenantB, ownerTokenB);
    }

    private sealed record Tenants(NpgsqlConnection Conn, string SlugA, string SlugB, Guid B, string OwnerTokenB) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Conn.ExecuteAsync("DELETE FROM tenants WHERE id = @id;", ("id", B));
            await Conn.DisposeAsync();
        }
    }
}
