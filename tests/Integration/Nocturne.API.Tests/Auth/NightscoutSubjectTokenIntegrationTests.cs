using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// The access tokens of <c>/api/v2/authorization/subjects</c>, by the requests the apps send: LoopFollow
/// posts a subject with the API secret, takes the <c>_id</c> of the answer and works the token out by
/// itself, and on a second setup reads the token from the list.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class NightscoutSubjectTokenIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Subjects = "/api/v2/authorization/subjects";
    private const string Digest = "318030bcdc470b9d05518755491a80239a640400";

    private static readonly string HashedSecret = HashUtils.Sha1Hex("a secret of the site");

    /// <summary>A caller that signs in with the site's API secret, sent as its SHA-1.</summary>
    private async Task<(HttpClient Client, Guid GrantId)> SecretCallerAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var grant = await AuthTestHelpers.SeedApiSecretGrantAsync(conn, Fixture.TenantId, Fixture.OwnerSubjectId, HashedSecret);
        return (WithSecret(HashedSecret), grant);
    }

    private HttpClient WithSecret(string secret)
    {
        var client = CreateHttpClient(ServiceNames.NocturneApi);
        client.DefaultRequestHeaders.Add("api-secret", secret);
        return client;
    }

    private static string WorkedOut(string hashedSecret, string id) =>
        $"loopfollow-{HashUtils.Sha1Hex(hashedSecret + id)[..16]}";

    private static async Task<JsonNode> PostAsync(HttpClient client, string name = "LoopFollow")
    {
        var response = await client.PostAsJsonAsync(Subjects, new { name, roles = new[] { "readable" }, notes = "" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return JsonNode.Parse(body)!;
    }

    private static async Task<JsonObject[]> ListAsync(HttpClient client)
    {
        var response = await client.GetAsync(Subjects);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return [.. JsonNode.Parse(body)!.AsArray().Select(s => s!.AsObject())];
    }

    private static string Id(JsonNode subject) => subject["_id"]!.GetValue<string>();

    private static string Token(JsonNode subject) => subject["accessToken"]!.GetValue<string>();

    private async Task<HttpStatusCode> QueryAsync(string token) =>
        (await ApiClient.GetAsync($"/api/v1/entries.json?count=1&token={token}")).StatusCode;

    private async Task<HttpStatusCode> BearerAsync(string token)
    {
        using var client = AuthTestHelpers.CreateBearerClient(Fixture, token);
        return (await client.GetAsync("/api/v1/entries.json?count=1")).StatusCode;
    }

    private Task<HttpResponseMessage> ExchangeAsync(string token) =>
        ApiClient.GetAsync($"/api/v2/authorization/request/{token}");

    private async Task SignsInEverywhereAsync(string token)
    {
        (await QueryAsync(token)).Should().Be(HttpStatusCode.OK);
        (await BearerAsync(token)).Should().Be(HttpStatusCode.OK);

        var exchanged = await ExchangeAsync(token);
        exchanged.StatusCode.Should().Be(HttpStatusCode.OK);
        var jwt = (await exchanged.Content.ReadFromJsonAsync<JsonNode>())!["token"]!.GetValue<string>();
        (await BearerAsync(jwt)).Should().Be(HttpStatusCode.OK);
    }

    private async Task IsRefusedEverywhereAsync(string token)
    {
        (await QueryAsync(token)).Should().Be(HttpStatusCode.Unauthorized);
        (await BearerAsync(token)).Should().Be(HttpStatusCode.Unauthorized);
        (await ExchangeAsync(token)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Puts a grant on the device subject, as an earlier version or an import left it.</summary>
    private async Task<Guid> SeedDeviceGrantAsync(string label, string? digest, string? tokenHash = null, bool imported = false)
    {
        // The first subject creates the device subject.
        using var owner = CreateAuthenticatedClient();
        await owner.DeleteAsync($"{Subjects}/{Id(await PostAsync(owner, "first"))}");

        var id = Guid.CreateVersion7();
        await using var conn = await OpenPostgresAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await conn.PinTenantAsync(Fixture.TenantId, local: true);
        await conn.ExecuteAsync(
            """
            INSERT INTO oauth_grants (id, tenant_id, subject_id, grant_type, scopes, label, token_hash, legacy_token_digest, is_migrated, created_at)
            SELECT @id, tenant_id, subject_id, 'direct', @scopes, @label, @tokenHash, @digest, @imported, now()
            FROM oauth_grants WHERE label = 'first' LIMIT 1;
            """,
            ("id", id), ("scopes", new[] { Scope.GlucoseRead }), ("label", label),
            ("tokenHash", (object?)tokenHash ?? DBNull.Value), ("digest", (object?)digest ?? DBNull.Value), ("imported", imported));
        await transaction.CommitAsync();
        return id;
    }

    private async Task InTenantAsync(string sql, params (string, object)[] parameters)
    {
        await using var conn = await OpenPostgresAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await conn.PinTenantAsync(Fixture.TenantId, local: true);
        (await conn.ExecuteAsync(sql, parameters)).Should().Be(1);
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task LoopFollowSetsItselfUpWithTheApiSecretAndReadsWithTheTokenItWorkedOut()
    {
        var (client, _) = await SecretCallerAsync();
        using var _client = client;

        var created = await PostAsync(client);
        var token = WorkedOut(HashedSecret, Id(created));

        Token(created).Should().Be(token);
        await SignsInEverywhereAsync(token);
        using var asSecret = WithSecret(HashUtils.Sha1Hex(token));
        (await asSecret.GetAsync("/api/v1/entries.json?count=1")).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await ScalarAsync<bool>("SELECT is_migrated FROM oauth_grants WHERE id = @id", Guid.Parse(Id(created)));
        stored.Should().BeFalse();
    }

    [Fact]
    public async Task ASecondSetupFindsTheTokenOfTheFirstInTheList()
    {
        var (client, _) = await SecretCallerAsync();
        using var _client = client;
        var created = await PostAsync(client);

        for (var read = 0; read < 2; read++)
        {
            var listed = (await ListAsync(client)).Should().ContainSingle().Subject;
            Token(listed).Should().Be(Token(created));
        }
    }

    [Theory]
    [InlineData("header", true)]
    [InlineData("header", false)]
    [InlineData("query", true)]
    [InlineData("query", false)]
    public async Task ATokenMadeWithANocturneKeyIsTheOneItsSha1GivesHoweverTheKeyIsSent(string transport, bool plaintext)
    {
        using var owner = CreateAuthenticatedClient();
        var key = $"noc_{Guid.NewGuid():N}";
        await using (var conn = await OpenPostgresAsync())
        {
            var grant = await AuthTestHelpers.SeedApiSecretGrantAsync(
                conn, Fixture.TenantId, Fixture.OwnerSubjectId, HashUtils.Sha1Hex(key));
            await conn.ExecuteAsync(
                "UPDATE oauth_grants SET token_hash = @hash WHERE id = @id;", ("hash", HashUtils.Sha256Hex(key)), ("id", grant));
        }

        var sent = plaintext ? key : HashUtils.Sha1Hex(key).ToUpperInvariant();
        using var client = transport == "header" ? WithSecret(sent) : CreateHttpClient(ServiceNames.NocturneApi);
        var response = await client.PostAsJsonAsync(
            transport == "header" ? Subjects : $"{Subjects}?secret={sent}", new { name = "LoopFollow", roles = new[] { "readable" } });
        var created = (await response.Content.ReadFromJsonAsync<JsonNode>())!;

        Token(created).Should().Be(WorkedOut(HashUtils.Sha1Hex(key), Id(created)));
        (await QueryAsync(Token(created))).Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASubjectMadeWithoutASecretHasOneTokenThatNoSentSecretGives(bool session)
    {
        await using var conn = await OpenPostgresAsync();
        var (subject, credential) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Bearer Owner");
        await AuthTestHelpers.SeedApiSecretGrantAsync(conn, Fixture.TenantId, Fixture.OwnerSubjectId, HashedSecret);
        // The bearer credential signs in, and the secret beside it does not.
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(
            Fixture, session ? await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject) : credential, HashedSecret);

        var created = await PostAsync(client);

        Token(created).Should().MatchRegex("^loopfollow-[0-9a-f]{16}$").And.NotBe(WorkedOut(HashedSecret, Id(created)));
        Token((await ListAsync(client)).Single()).Should().Be(Token(created));
        await SignsInEverywhereAsync(Token(created));
    }

    [Fact]
    public async Task ASubjectWithNoDigestIsListedWithoutATokenAndASecondSetupMakesANewOneThatComesFirst()
    {
        var old = $"noc_{Guid.NewGuid():N}";
        await SeedDeviceGrantAsync("LoopFollow", digest: null, tokenHash: HashUtils.Sha256Hex(old));
        var (client, _) = await SecretCallerAsync();
        using var _client = client;

        (await ListAsync(client)).Should().ContainSingle().Which.ContainsKey("accessToken").Should().BeFalse();
        var created = await PostAsync(client);

        var listed = await ListAsync(client);
        listed.Should().HaveCount(2);
        Token(listed[0]).Should().Be(Token(created));
        listed[1].ContainsKey("accessToken").Should().BeFalse();
        (await QueryAsync(old)).Should().Be(HttpStatusCode.OK, "a token this API made before keeps working");
    }

    [Fact]
    public async Task AnImportedSubjectIsListedWithItsNightscoutTokenAndANewNameLeavesTheOldTokenWorking()
    {
        const string token = "phone-318030bcdc470b9d";
        var id = await SeedDeviceGrantAsync("phone", Digest, HashUtils.Sha256Hex(token), imported: true);
        using var client = CreateAuthenticatedClient();
        Token((await ListAsync(client)).Single()).Should().Be(token);

        var renamed = await client.PutAsJsonAsync(Subjects, new { _id = id, name = "Tablet", roles = new[] { "readable" } });

        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        renamed.Headers.CacheControl!.NoStore.Should().BeTrue();
        const string current = "tablet-318030bcdc470b9d";
        Token((await renamed.Content.ReadFromJsonAsync<JsonNode>())!).Should().Be(current);
        Token((await ListAsync(client)).Single()).Should().Be(current);
        await SignsInEverywhereAsync(token);
        await SignsInEverywhereAsync(current);
    }

    [Fact]
    public async Task ATokenOutlivesTheSecretItWasMadeWithAndEndsWithItsSubject()
    {
        var (client, secretGrant) = await SecretCallerAsync();
        using var _client = client;
        var created = await PostAsync(client);

        await InTenantAsync("UPDATE oauth_grants SET revoked_at = now() WHERE id = @id;", ("id", secretGrant));

        (await client.GetAsync(Subjects)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await SignsInEverywhereAsync(Token(created));

        using var owner = CreateAuthenticatedClient();
        (await owner.DeleteAsync($"{Subjects}/{Id(created)}")).IsSuccessStatusCode.Should().BeTrue();

        await IsRefusedEverywhereAsync(Token(created));
        (await ListAsync(owner)).Should().BeEmpty();
    }

    /// <summary>
    /// LoopFollow 9.1.0 tests an address and a token with this request, and shows its page for a token only on a 401.
    /// It sends an empty token when it has none. xDrip4iOS, the install scripts and uptime monitors send none at all.
    /// </summary>
    [Theory]
    [InlineData("", HttpStatusCode.OK)]
    [InlineData("?token=", HttpStatusCode.Unauthorized)]
    [InlineData("?token=noc_wrong", HttpStatusCode.Unauthorized)]
    public async Task TheStatusThatLoopFollowAsksFirstIsRefusedForAnEmptyOrWrongToken(string query, HttpStatusCode status)
    {
        using var anonymous = CreateHttpClient(ServiceNames.NocturneApi);

        (await anonymous.GetAsync("/api/v1/entries.json?count=1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync($"/api/v1/status.json{query}")).StatusCode.Should().Be(status);
    }

    /// <summary>What the box "Create API token" and the setup guide preselect for LoopFollow.</summary>
    private static string[] LoopFollowScopes()
    {
        var apps = File.ReadAllText(Path.Combine(
            RepoTree.Root, "src", "Web", "packages", "app", "src", "lib", "constants", "token-apps.ts"));
        var scopes = Regex.Match(apps, @"\bloopfollow: \{[^}]*?scopes: \[([^\]]*)\]").Groups[1].Value;
        return [.. Regex.Matches(scopes, "\"([^\"]+)\"").Select(scope => scope.Groups[1].Value)];
    }

    /// <summary>The requests of LoopFollow 9.1.0 and its watch app for data, with what each answer must hold.</summary>
    private static (string Path, string Holds)[] LoopFollowReads()
    {
        var now = DateTimeOffset.UtcNow;
        var (since, until) = (now.AddDays(-1), now.AddMinutes(1));
        static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string Newest(string eventType) =>
            $"treatments.json?find[eventType]={eventType}&find[created_at][$gte]={Iso(since)}&find[created_at][$lte]={Iso(until)}&count=1";
        return
        [
            ($"v1/entries.json?count=576&find[date][$gte]={since.ToUnixTimeMilliseconds()}&find[type][$ne]=cal", "\"sgv\":123"),
            ($"v1/treatments.json?find[created_at][$gte]={Iso(since)}&find[created_at][$lte]={Iso(until)}&count=5000", "\"insulin\":1.5"),
            ($"v1/{Newest("Site%20Change")}", "Site Change"),
            ($"v1/{Newest("Sensor%20Start")}", "Sensor Start"),
            ($"v1/{Newest("Insulin%20Change")}", "Insulin Change"),
            ("v1/devicestatus.json?count=1", "\"iob\":2.5"),
            ($"v1/devicestatus.json?count=30&find[created_at][$gte]={Iso(since)}&find[created_at][$lt]={Iso(until)}", "\"iob\":2.5"),
            ($"v1/devicestatus.json?count=1&find[created_at][$gte]={Iso(since)}&find[created_at][$lte]={Iso(until)}&find[$or][0][loop][$exists]=true&find[$or][1][openaps][$exists]=true", "\"iob\":2.5"),
            ($"v1/profiles.json?count=1&find[startDate][$lte]={Iso(until)}", "\"basal\""),
            ("v2/properties/dbsize", "dbsize"),
        ];
    }

    private async Task SeedForLoopFollowAsync()
    {
        using var uploader = CreateAuthenticatedClient();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        async Task Upload(string collection, object records)
        {
            var answer = await uploader.PostAsJsonAsync($"/api/v1/{collection}", records);
            answer.IsSuccessStatusCode.Should().BeTrue(await answer.Content.ReadAsStringAsync());
        }

        await Upload("entries", new[] { new { type = "sgv", sgv = 123, date = at.ToUnixTimeMilliseconds(), dateString = at.ToString("O"), device = "test" } });
        await Upload("treatments", new object[]
        {
            new { eventType = "Correction Bolus", insulin = 1.5, created_at = at.ToString("O"), enteredBy = "test" },
            new { eventType = "Site Change", created_at = at.ToString("O"), enteredBy = "test" },
            new { eventType = "Sensor Start", created_at = at.ToString("O"), enteredBy = "test" },
            new { eventType = "Insulin Change", created_at = at.ToString("O"), enteredBy = "test" },
        });
        await Upload("devicestatus", new
        {
            device = "loop://test", created_at = at.ToString("O"),
            loop = new { timestamp = at.ToString("O"), version = "3", iob = new { iob = 2.5, timestamp = at.ToString("O") } },
        });
        await Upload("profile", new
        {
            defaultProfile = "Default", startDate = at.AddHours(-1).ToString("O"), units = "mg/dl", enteredBy = "Loop",
            store = new
            {
                Default = new
                {
                    dia = 6, units = "mg/dl", timezone = "UTC",
                    basal = new[] { new { time = "00:00", value = 1.0 } },
                    carbratio = new[] { new { time = "00:00", value = 10.0 } },
                    sens = new[] { new { time = "00:00", value = 50.0 } },
                    target_low = new[] { new { time = "00:00", value = 100.0 } },
                    target_high = new[] { new { time = "00:00", value = 110.0 } },
                },
            },
        });
    }

    /// <summary>A token made as the box "Create API token" makes it.</summary>
    private async Task<string> TokenAsync(string[] scopes)
    {
        using var session = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var made = await session.PostAsJsonAsync("/api/auth/direct-grants", new { label = "LoopFollow", scopes });
        var body = await made.Content.ReadAsStringAsync();
        made.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["token"]!.GetValue<string>();
    }

    [Fact]
    public async Task TheTokenOfTheGuideAnswersEachReadOfLoopFollowAndNoWrite()
    {
        await SeedForLoopFollowAsync();
        var token = await TokenAsync(LoopFollowScopes());

        (await ApiClient.GetAsync($"/api/v1/status.json?token={token}")).StatusCode.Should().Be(HttpStatusCode.OK);
        foreach (var (path, holds) in LoopFollowReads())
        {
            var answer = await ApiClient.GetAsync($"/api/{path}{(path.Contains('?') ? '&' : '?')}token={token}");
            var body = await answer.Content.ReadAsStringAsync();
            answer.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {body}");
            body.Should().Contain(holds, path);
        }

        using var app = AuthTestHelpers.CreateBearerClient(Fixture, token);
        foreach (var path in new[]
                 {
                     "/api/v1/entries", "/api/v1/treatments", "/api/v1/devicestatus", "/api/v1/profile", "/api/v2/notifications/loop", Subjects,
                 })
            (await app.PostAsJsonAsync(path, new { })).StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
        (await app.GetAsync(Subjects)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LoopFollowNeedsEachPermissionOfTheTokenOfTheGuide()
    {
        var scopes = LoopFollowScopes();
        scopes.Should().HaveCountGreaterThan(1).And.OnlyContain(scope => scope.EndsWith(".read"));
        foreach (var left in scopes)
        {
            var token = await TokenAsync([.. scopes.Where(scope => scope != left)]);
            var answers = await Task.WhenAll(LoopFollowReads().Select(read =>
                ApiClient.GetAsync($"/api/{read.Path}{(read.Path.Contains('?') ? '&' : '?')}token={token}")));
            answers.Should().Contain(answer => answer.StatusCode == HttpStatusCode.Forbidden, $"nothing needs {left}");
        }
    }

    [Theory]
    [InlineData("demo")]
    [InlineData("clamped")]
    [InlineData("ending credential")]
    [InlineData("ending membership")]
    [InlineData("deactivated")]
    public async Task ACallerWhoCouldNotMakeATokenIsListedTheSubjectWithoutIt(string caller)
    {
        using var owner = CreateAuthenticatedClient();
        var made = await PostAsync(owner);
        await using var conn = await OpenPostgresAsync();
        var (subject, credential) = caller == "clamped"
            ? await AuthTestHelpers.SeedHistoryClampedSubjectAsync(conn, Fixture.TenantId, "Limited Caller")
            : await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Limited Caller");
        if (caller == "deactivated")
            credential = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject);
        using var client = AuthTestHelpers.CreateBearerClient(Fixture, credential);
        if (caller != "clamped")
            Token((await ListAsync(client)).Single()).Should().Be(Token(made), "nothing limits the caller yet");

        if (caller == "demo")
            await conn.ExecuteAsync("UPDATE subjects SET is_demo_subject = true WHERE id = @id;", ("id", subject));
        if (caller == "deactivated")
            await conn.ExecuteAsync("UPDATE subjects SET is_active = false WHERE id = @id;", ("id", subject));
        if (caller == "ending credential")
            await InTenantAsync("UPDATE oauth_grants SET expires_at = now() + interval '1 day' WHERE subject_id = @id;", ("id", subject));
        if (caller == "ending membership")
            await InTenantAsync("UPDATE tenant_members SET access_ends_at = now() + interval '1 day' WHERE subject_id = @id;", ("id", subject));

        var listed = (await ListAsync(client)).Should().ContainSingle().Subject;

        Id(listed).Should().Be(Id(made));
        listed.ContainsKey("accessToken").Should().BeFalse();
        if (caller == "demo")
        {
            (await client.PutAsJsonAsync(Subjects, new { _id = Id(made), name = "LoopFollow" }))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden, "the demo account edits no token");
        }
        else if (caller is not "deactivated")
        {
            var put = await client.PutAsJsonAsync(Subjects, new { _id = Id(made), name = "LoopFollow" });
            put.StatusCode.Should().Be(HttpStatusCode.OK);
            (await put.Content.ReadFromJsonAsync<JsonObject>())!.ContainsKey("accessToken").Should().BeFalse();
        }

        if (caller is "clamped" or "ending credential" or "ending membership")
        {
            var own = await PostAsync(client, "own");
            Token((await ListAsync(client)).Single(s => Id(s) == Id(own))).Should().Be(Token(own), "the caller could make this one");
        }
    }

    [Fact]
    public async Task RolesAndNotesComeBackAsTheyWereSent()
    {
        using var client = CreateAuthenticatedClient();
        var response = await client.PostAsJsonAsync(
            Subjects, new { name = "uploader", roles = new[] { "readable", null, "status-only" }, notes = "By the bed" });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        ShouldShow(created, ["readable", "status-only"], "By the bed");
        ShouldShow((await ListAsync(client)).Single(), ["readable", "status-only"], "By the bed");

        await PutAsync(client, new { _id = Id(created), name = "uploader 2" }, ["readable", "status-only"], "By the bed");
        await PutAsync(client, new { _id = Id(created), name = "uploader 2", roles = Array.Empty<string>() }, ["readable", "status-only"], "By the bed");
        (await CanUploadAsync(Token(created))).Should().BeFalse();
        await PutAsync(client, new { _id = Id(created), name = "uploader 2", roles = new[] { "devicestatus-upload" }, notes = "" }, ["devicestatus-upload"], "");
        (await CanUploadAsync(Token(created))).Should().BeTrue();
    }

    [Theory]
    [InlineData("devicestatus-upload", "/api/v1/devicestatus", "/api/v1/activity")]
    [InlineData("activity", "/api/v1/activity", "/api/v1/devicestatus")]
    public async Task ATokenOfAnUploadRoleReachesItsOwnKindOnly(string role, string own, string other)
    {
        using var client = CreateAuthenticatedClient();
        var response = await client.PostAsJsonAsync(Subjects, new { name = role, roles = new[] { role } });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var token = Token((await response.Content.ReadFromJsonAsync<JsonNode>())!);

        using var bearer = AuthTestHelpers.CreateBearerClient(Fixture, token);
        object device = new { device = "test", created_at = "2026-01-01T00:00:00Z", uploaderBattery = 50 };
        object heartRate = new { type = "hr-bpm", timeStamp = 1767225600000, bpm = 70, device = "watch" };
        var (ownRecord, otherRecord) = role == "activity" ? (heartRate, device) : (device, heartRate);
        (await bearer.PostAsJsonAsync(own, ownRecord)).IsSuccessStatusCode.Should().BeTrue();
        (await bearer.GetAsync(own)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await bearer.PostAsJsonAsync(other, otherRecord)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await bearer.GetAsync(other)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ASubjectWithNoStoredRoleNamesListsItsPermissionsAndNoNotes()
    {
        await SeedDeviceGrantAsync("older", Digest);
        using var client = CreateAuthenticatedClient();

        var listed = (await ListAsync(client)).Single();

        listed["roles"]!.AsArray().Select(r => r!.GetValue<string>()).Should().Contain("api:entries:read").And.NotContain("readable");
        listed["notes"].Should().BeNull();
    }

    private static void ShouldShow(JsonObject subject, string[] roles, string notes)
    {
        subject["roles"]!.AsArray().Select(r => r!.GetValue<string>()).Should().Equal(roles);
        subject["notes"]!.GetValue<string>().Should().Be(notes);
    }

    private static async Task PutAsync(HttpClient client, object body, string[] roles, string notes)
    {
        var response = await client.PutAsJsonAsync(Subjects, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        ShouldShow((await response.Content.ReadFromJsonAsync<JsonObject>())!, roles, notes);
        ShouldShow((await ListAsync(client)).Single(), roles, notes);
    }

    private async Task<bool> CanUploadAsync(string token)
    {
        using var client = AuthTestHelpers.CreateBearerClient(Fixture, token);
        var response = await client.PostAsJsonAsync(
            "/api/v1/devicestatus", new { device = "test", created_at = "2026-01-01T00:00:00Z", uploaderBattery = 50 });
        return response.StatusCode switch
        {
            HttpStatusCode.OK or HttpStatusCode.Created => true,
            HttpStatusCode.Forbidden => false,
            _ => throw new InvalidOperationException($"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}"),
        };
    }

    [Fact]
    public async Task ATokenMadeByAMemberWhoseAccessEndsIsShownOnlyWhatEndsWithIt()
    {
        using var owner = CreateAuthenticatedClient();
        var lasting = await PostAsync(owner);
        await using var conn = await OpenPostgresAsync();
        var (member, credential) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Ending Member");
        await InTenantAsync("UPDATE tenant_members SET access_ends_at = now() + interval '1 day' WHERE subject_id = @id;", ("id", member));
        using var byMember = AuthTestHelpers.CreateBearerClient(Fixture, credential);
        var response = await byMember.PostAsJsonAsync(Subjects, new { name = "script", roles = new[] { "admin" } });
        var script = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        using var byScript = AuthTestHelpers.CreateBearerClient(Fixture, Token(script));

        var listed = await ListAsync(byScript);

        listed.Single(s => Id(s) == Id(lasting)).ContainsKey("accessToken").Should().BeFalse();
        Token(listed.Single(s => Id(s) == Id(script))).Should().Be(Token(script));
    }

    private async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        return await conn.ScalarAsync<T>(sql, ("id", id));
    }
}
