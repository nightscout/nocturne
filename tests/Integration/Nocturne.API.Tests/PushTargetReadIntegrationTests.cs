using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Analytics;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A profile names the phone remote commands go to for the uploader and the site's own tokens, on every route
/// that serves one, and for nobody else (<see cref="Nocturne.API.Authorization.PushTargetReadGuard"/>).
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class PushTargetReadIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : LoopAnalysisIntegrationTestBase(fixture, output)
{
    private const string LoopToken = "loop-phone-token";
    private const string TrioToken = "trio-phone-token";
    private const string WatchToken = "watch-phone-token";
    private const string RegisteredToken = "registered-phone-token";
    private const string RegisteredWatch = "registered-watch-token";
    private const string Bundle = "org.example.bundle";
    private const string Team = "TEAMID1234";

    private static readonly string[] PushTarget =
        [LoopToken, TrioToken, WatchToken, RegisteredToken, RegisteredWatch, Bundle, Team];

    private const string StoreName = "Push";

    private static readonly string[] LegacyReads =
    [
        "/api/v1/profile", "/api/v1/profile/current", "/api/v1/profiles.json?count=10",
        "/api/v3/profile?limit=10", "/api/v3/profile/history/1",
        "/api/v4/profile/records",
    ];

    private static readonly string[] SettingsReads =
    [
        "/api/v4/profile/settings", $"/api/v4/profile/settings/by-name/{StoreName}", "/api/v4/profile/summary",
        "/api/v4/profile/remote-control", "/api/v4/profile/remote-control/trio",
    ];

    private static readonly string[] CombinedReads =
        ["/api/v2/ddata", "/api/v2/ddata/at", "/api/v2/ddata/raw"];

    private async Task<string[]> SeedAsync()
    {
        using var uploader = CreateAuthenticatedClient();
        var start = DateTime.UtcNow.AddHours(-2);
        var stored = await uploader.PostAsJsonAsync("/api/v1/profile", new JsonObject
        {
            ["_id"] = Guid.NewGuid().ToString("N")[..24],
            ["defaultProfile"] = StoreName,
            ["startDate"] = start.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["units"] = "mg/dl",
            ["enteredBy"] = "Loop",
            ["deviceToken"] = TrioToken,
            ["bundleIdentifier"] = Bundle,
            ["teamID"] = Team,
            ["watchDeviceToken"] = WatchToken,
            ["loopSettings"] = new JsonObject
            {
                ["deviceToken"] = LoopToken, ["bundleIdentifier"] = Bundle, ["dosingEnabled"] = true, ["maximumBolus"] = 7,
            },
            ["store"] = new JsonObject
            {
                [StoreName] = new JsonObject
                {
                    ["dia"] = 6, ["units"] = "mg/dl", ["timezone"] = "UTC",
                    ["basal"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 1 }),
                    ["carbratio"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 10 }),
                    ["sens"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 50 }),
                    ["target_low"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 100 }),
                    ["target_high"] = new JsonArray(new JsonObject { ["time"] = "00:00", ["value"] = 110 }),
                },
            },
        });
        stored.StatusCode.Should().Be(HttpStatusCode.OK, await stored.Content.ReadAsStringAsync());

        var id = JsonNode.Parse(await uploader.GetStringAsync("/api/v1/profile/current"))!["_id"]!.GetValue<string>();
        var row = JsonNode.Parse(await uploader.GetStringAsync($"/api/v4/profile/settings/by-name/{StoreName}"))!
            .AsArray()[0]!["id"]!.GetValue<string>();
        return [$"/api/v1/profile/{id}", $"/api/v3/profile/{id}", $"/api/v4/profile/settings/{row}"];
    }

    private static async Task RegisterAsync(HttpClient uploader)
    {
        var registered = await uploader.PutAsJsonAsync("/api/v4/profile/remote-control/trio", new
        {
            deviceToken = RegisteredToken, bundleIdentifier = Bundle, isAPNSProduction = true, teamID = Team,
            remoteCommands = new[] { "bolus" }, extraFields = new { watchDeviceToken = RegisteredWatch },
        });
        registered.IsSuccessStatusCode.Should().BeTrue(await registered.Content.ReadAsStringAsync());
    }

    private static async Task<string> ReadAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {body}");
        return body;
    }

    private async Task<HttpClient> FollowerAsync(bool session)
    {
        await using var conn = await OpenPostgresAsync();
        var (subjectId, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, $"Push follower {Guid.NewGuid():N}", [Scope.GlucoseRead, Scope.TherapyRead]);
        return AuthTestHelpers.CreateBearerClient(
            Fixture, session ? await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId) : token);
    }

    private async Task<HttpClient> ApprovedAppAsync()
    {
        const string scope = "glucose.read therapy.read";
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(owner, scope: scope);
        var tokens = await AuthTestHelpers.ExecutePkceFlowAsync(owner, clientId, scope: scope);
        return AuthTestHelpers.CreateBearerClient(Fixture, tokens.AccessToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReaderOfTheTherapy_GetsTheProfileWithoutThePhone(bool registered)
    {
        string[] reads = [.. await SeedAsync(), .. LegacyReads, .. SettingsReads, .. CombinedReads];
        if (registered)
        {
            using var uploader = CreateAuthenticatedClient();
            await RegisterAsync(uploader);
        }
        else
        {
            reads = [.. reads.Where(path => !path.EndsWith("/trio", StringComparison.Ordinal))];
        }

        using var guest = await CreateGuestClientAsync(fullHistory: true, Scope.GlucoseRead, Scope.TherapyRead);
        using var follower = await FollowerAsync(session: true);
        using var followersToken = await FollowerAsync(session: false);
        using var app = await ApprovedAppAsync();
        foreach (var (name, reader) in new[]
                 {
                     ("guest", guest), ("follower", follower), ("follower's token", followersToken), ("app", app),
                 })
        {
            foreach (var path in reads)
                (await ReadAsync(reader, path)).Should().NotContainAny(PushTarget, $"{name} reads {path}");

            (await ReadAsync(reader, "/api/v1/profile/current")).Should().Contain(StoreName)
                .And.Contain("\"maximumBolus\":7");
        }
    }

    [Fact]
    public async Task AVisitorOfTheShareLink_GetsTheCombinedReadWithoutThePhone()
    {
        await SeedAsync();
        using var visitor = await CreateShareClientAsync(fullHistory: true, Scope.GlucoseRead);

        foreach (var path in CombinedReads)
            (await ReadAsync(visitor, path)).Should().NotContainAny(PushTarget, path);
    }

    /// <summary>A find that names the phone matches as if the profile did not.</summary>
    [Fact]
    public async Task AFindByThePhone_FindsNothingForAReader()
    {
        await SeedAsync();
        using var follower = await FollowerAsync(session: true);
        using var uploader = CreateAuthenticatedClient();
        const string find = $"/api/v1/profiles.json?count=10&find[deviceToken]={TrioToken}";

        JsonNode.Parse(await ReadAsync(uploader, find))!.AsArray().Should().NotBeEmpty();
        JsonNode.Parse(await ReadAsync(follower, find))!.AsArray().Should().BeEmpty();
    }

    /// <summary>LoopFollow and Loop Caregiver read the phone off the newest document with a token that only reads.</summary>
    [Fact]
    public async Task TheUploaderAndTheSitesOwnReadingToken_GetThePhone()
    {
        var own = await SeedAsync();
        using var uploader = CreateAuthenticatedClient();
        using var readingToken = await CreateTokenClientAsync(Scope.GlucoseRead, Scope.TherapyRead);
        using var writingApp = await CreateTokenClientAsync(Scope.TherapyReadWrite);

        foreach (var client in new[] { uploader, readingToken, writingApp })
        {
            foreach (var path in LegacyReads.Concat(own).Where(path => !path.Contains("/settings/")))
                (await ReadAsync(client, path)).Should().ContainAll([LoopToken, TrioToken, WatchToken, Bundle, Team], path);
        }

        foreach (var path in CombinedReads)
            (await ReadAsync(readingToken, path)).Should().Contain(TrioToken, path);

        await RegisterAsync(uploader);
        (await ReadAsync(readingToken, "/api/v1/profiles.json?count=1")).Should().ContainAll(RegisteredToken, RegisteredWatch);
        (await ReadAsync(readingToken, "/api/v4/profile/remote-control/trio")).Should().Contain(RegisteredToken);
    }
}
