using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An app granted the treatments scope writes treatments, and leaves the stored profile switches to one
/// that holds the therapy scope (<see cref="Nocturne.API.Authorization.ProfileSwitchWriteScopeGuard"/>).
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class ProfileSwitchWriteScopeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static JsonObject Treatment(string type, DateTime at, string? id = null)
    {
        var treatment = new JsonObject
        {
            ["eventType"] = type,
            ["created_at"] = at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            ["enteredBy"] = "switch-scope",
            ["app"] = "switch-scope",
            ["date"] = new DateTimeOffset(at).ToUnixTimeMilliseconds(),
        };
        if (type == "Profile Switch")
            treatment["profile"] = "Night";
        else
            treatment["notes"] = "x";
        if (id is not null)
            treatment["_id"] = id;
        return treatment;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAppWithTheTreatmentsScope_LeavesAStoredSwitchAsItIs(bool clamped)
    {
        var owner = CreateAuthenticatedClient();
        // Outside the 24-hour window, so a clamped caller's own reads do not show the switch.
        var at = DateTime.UtcNow.AddDays(-3);
        (await owner.PostAsJsonAsync("/api/v1/treatments", new[] { Treatment("Profile Switch", at) }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredSwitchAsync(owner, at);
        var id = stored["_id"]!.GetValue<string>();
        using var app = await AppAsync(clamped, "treatments.readwrite");

        foreach (var refused in new[]
                 {
                     await app.PostAsJsonAsync("/api/v1/treatments", new[] { Treatment("Profile Switch", DateTime.UtcNow) }),
                     await app.PostAsJsonAsync("/api/v3/treatments", Treatment("Profile Switch", DateTime.UtcNow)),
                     await app.PostAsJsonAsync("/api/v1/treatments", new[] { Treatment("Note", at, id) }),
                     await app.PutAsJsonAsync("/api/v1/treatments", Treatment("Note", at, id)),
                     await app.PutAsJsonAsync($"/api/v3/treatments/{id}", Treatment("Note", at)),
                     await app.DeleteAsync($"/api/v1/treatments/{id}"),
                     await app.DeleteAsync($"/api/v3/treatments/{id}"),
                 })
        {
            refused.StatusCode.Should().Be(
                HttpStatusCode.Forbidden, $"{refused.RequestMessage!.Method} {refused.RequestMessage.RequestUri}");
        }

        (await StoredSwitchAsync(owner, at)).ToJsonString().Should().Be(stored.ToJsonString());
        (await app.PostAsJsonAsync("/api/v1/treatments", new[] { Treatment("Note", DateTime.UtcNow) }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherTreatmentUnderTheIdOfASwitch_LeavesItAsItIs(bool clamped)
    {
        var owner = CreateAuthenticatedClient();
        var at = DateTime.UtcNow.AddDays(-4);
        var id = Guid.NewGuid().ToString();
        var sent = Treatment("Profile Switch", at);
        sent["syncIdentifier"] = id;
        (await owner.PostAsJsonAsync("/api/v1/treatments", new[] { sent })).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredSwitchAsync(owner, at);
        using var app = await AppAsync(clamped, "treatments.readwrite");
        JsonObject Note()
        {
            var note = Treatment("Note", at);
            note["syncIdentifier"] = id;
            return note;
        }

        (await app.PostAsJsonAsync("/api/v1/treatments", new[] { Note() })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.PostAsJsonAsync("/api/v3/treatments", Note())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await app.PostAsJsonAsync("/api/v3/treatments/bulk", new[] { Note() })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AddOverTheSocketAsync(app, Treatment("Note", at, stored["_id"]!.GetValue<string>()))).Should().Contain("Not permitted");

        (await StoredSwitchAsync(owner, at)).ToJsonString().Should().Be(stored.ToJsonString());
    }

    [Fact]
    public async Task ADoseStoredUnderTheIdOfASwitch_IsWrittenWithTheTherapyScope()
    {
        var owner = CreateAuthenticatedClient();
        var at = DateTime.UtcNow.AddDays(-7);
        var id = Guid.NewGuid().ToString("N")[..24];
        var sent = Treatment("Profile Switch", at, id);
        sent["insulin"] = 1;
        (await owner.PostAsJsonAsync("/api/v1/treatments", new[] { sent })).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredActivationAsync(id);
        stored.Should().NotBeNull();
        using var app = await AppAsync(clamped: false, "treatments.read treatments.readwrite");
        JsonObject Dose(string type, string? identifier)
        {
            var dose = Treatment(type, at);
            dose["insulin"] = 1;
            if (identifier is not null)
                dose["identifier"] = identifier;
            return dose;
        }

        foreach (var refused in new[]
                 {
                     await app.PostAsJsonAsync("/api/v3/treatments", Dose("Correction Bolus", id)),
                     await app.PutAsJsonAsync($"/api/v3/treatments/{id}", Dose("Correction Bolus", null)),
                     await app.PatchAsJsonAsync($"/api/v3/treatments/{id}", new JsonObject { ["notes"] = "y" }),
                     await app.DeleteAsync($"/api/v3/treatments/{id}"),
                 })
        {
            refused.StatusCode.Should().Be(
                HttpStatusCode.Forbidden, $"{refused.RequestMessage!.Method} {refused.RequestMessage.RequestUri}");
        }

        // With no id it is a dose of its own.
        (await app.PostAsJsonAsync("/api/v3/treatments", Dose("Correction Bolus", null))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await StoredActivationAsync(id)).Should().Be(stored);
    }

    [Theory]
    [InlineData("uuid")]
    [InlineData("own id")]
    [InlineData("hash")]
    public async Task ACreateUnderAnotherFormOfTheIdOfASwitch_NeedsTheTherapyScope(string form)
    {
        var owner = CreateAuthenticatedClient();
        var at = DateTime.UtcNow.AddDays(-11);
        var key = form == "uuid" ? Guid.NewGuid().ToString() : $"switch-{Guid.NewGuid():N}";
        (await owner.PostAsJsonAsync("/api/v1/treatments", new[] { Treatment("Profile Switch", at, key) }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = (await StoredActivationAsync(key))!;
        var id = form == "own id" ? JsonNode.Parse(stored)!["id"]!.GetValue<string>() : Nocturne.Core.Models.MongoObjectId.Coerce(key);
        using var app = await AppAsync(clamped: false, "treatments.read treatments.readwrite");

        var answer = await app.PostAsJsonAsync("/api/v1/treatments", new[] { Treatment("Note", at, id) });

        answer.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await StoredActivationAsync(key)).Should().Be(stored);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANoteUnderTheSyncIdentifierOfAnEffectiveSwitch_LeavesItAsItIs(bool isValid)
    {
        var owner = CreateAuthenticatedClient();
        var at = DateTime.UtcNow.AddDays(-12).AddHours(isValid ? 1 : 2);
        var key = Guid.NewGuid().ToString("N")[..24];
        var sync = $"sync-{Guid.NewGuid():N}";
        var effective = Treatment("Note", at, key);
        effective["originalProfileName"] = "Night";
        effective["syncIdentifier"] = sync;
        (await owner.PostAsJsonAsync("/api/v1/treatments", new[] { effective })).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredActivationAsync(key);
        stored.Should().NotBeNull();
        using var app = await AppAsync(clamped: false, "treatments.read treatments.readwrite");
        var note = Treatment("Note", at);
        note["syncIdentifier"] = sync;
        note["isValid"] = isValid;

        await app.PostAsJsonAsync("/api/v1/treatments", new[] { note });

        (await StoredActivationAsync(key)).Should().Be(stored);
    }

    [Fact]
    public async Task ADoseStoredBesideASwitch_IsWrittenWithTheTherapyScopeByItsOwnIdToo()
    {
        var owner = CreateAuthenticatedClient();
        var at = DateTime.UtcNow.AddDays(-9);
        var id = Guid.NewGuid().ToString("N")[..24];
        var sent = Treatment("Profile Switch", at, id);
        sent["insulin"] = 1;
        sent["carbs"] = 10;
        (await owner.PostAsJsonAsync("/api/v1/treatments", new[] { sent })).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredActivationAsync(id);
        var dose = await StoredBolusIdAsync(id);
        using var app = await AppAsync(clamped: false, "treatments.read treatments.readwrite");
        JsonObject Replacement(string? named)
        {
            var replacement = Treatment("Correction Bolus", at, named);
            replacement["insulin"] = 2;
            return replacement;
        }

        var answers = new List<string>();
        foreach (var name in new[] { dose.ToString("N")[..24], dose.ToString() })
        {
            foreach (var write in new Func<Task<HttpResponseMessage>>[]
                     {
                         () => app.PatchAsJsonAsync($"/api/v3/treatments/{name}", new JsonObject { ["profile"] = "Day" }),
                         () => app.PatchAsJsonAsync($"/api/v3/treatments/{name}", new JsonObject { ["eventType"] = "Note" }),
                         () => app.PutAsJsonAsync($"/api/v3/treatments/{name}", Replacement(null)),
                         () => app.PutAsJsonAsync("/api/v1/treatments", Replacement(name)),
                         () => app.PostAsJsonAsync("/api/v1/treatments", new[] { Replacement(name) }),
                     })
            {
                var answer = await write();
                var kept = await StoredActivationAsync(id) == stored;
                answers.Add($"{answer.RequestMessage!.Method} {answer.RequestMessage.RequestUri!.AbsolutePath} {name.Length}: {(int)answer.StatusCode} {kept}");
            }
        }

        answers.Should().OnlyContain(answer => answer.EndsWith(": 403 True"));
        (await StoredActivationAsync(id)).Should().Be(stored);
    }

    [Fact]
    public async Task ANoteAtTheTimeOfAnEffectiveSwitch_IsStoredBesideIt()
    {
        var owner = CreateAuthenticatedClient();
        using var app = await AppAsync(clamped: false, "treatments.read treatments.readwrite");
        var minute = 0;
        foreach (var write in new Func<JsonObject, Task>[]
                 {
                     note => app.PostAsJsonAsync("/api/v1/treatments", new[] { note }),
                     note => app.PutAsJsonAsync("/api/v1/treatments", note),
                     note => AddOverTheSocketAsync(app, note),
                 })
        {
            var at = DateTime.UtcNow.AddHours(-5).AddMinutes(10 * minute++);
            var effective = Treatment("Note", at);
            effective["originalProfileName"] = "Night";
            (await owner.PostAsJsonAsync("/api/v1/treatments", new[] { effective })).StatusCode.Should().Be(HttpStatusCode.OK);
            var before = (await NotesAtAsync(owner, at)).Should().ContainSingle().Which;

            var note = Treatment("Note", at);
            note["notes"] = "beside";
            await write(note);

            var after = await NotesAtAsync(owner, at);
            after.Should().HaveCount(2);
            after.Should().ContainSingle(t => t.ToJsonString() == before.ToJsonString());
        }
    }

    [Theory]
    [InlineData("""{"originalProfileName":"Night"}""")]
    [InlineData("""{"originalProfileName":"Night","ORIGINALPROFILENAME":""}""")]
    [InlineData("""{"originalProfileName":5}""")]
    [InlineData("""{"originalProfileName":true}""")]
    public async Task APatchThatMakesAnEffectiveSwitchOfANote_NeedsTheTherapyScope(string patch)
    {
        using var app = await AppAsync(clamped: false, "treatments.read treatments.readwrite");
        var made = await app.PostAsJsonAsync("/api/v3/treatments", Treatment("Note", DateTime.UtcNow.AddMinutes(-5)));
        var id = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["identifier"]!.GetValue<string>();

        Task<HttpResponseMessage> Patch(string body) =>
            app.PatchAsync($"/api/v3/treatments/{id}", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        (await Patch(patch)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Patch("""{"notes":"y"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("therapy.read", HttpStatusCode.Forbidden)]
    [InlineData("therapy.readwrite", HttpStatusCode.OK)]
    public async Task AMembersOwnToken_WritesASwitchWhenTheMemberMay(string therapy, HttpStatusCode expected)
    {
        await using var conn = await OpenPostgresAsync();
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, $"Switch member {Guid.NewGuid():N}", ["treatments.readwrite", therapy]);
        using var member = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
        var made = await member.PostAsJsonAsync("/api/auth/direct-grants", new { label = "own", scopes = new[] { "treatments.readwrite" } });
        var body = await made.Content.ReadAsStringAsync();
        made.IsSuccessStatusCode.Should().BeTrue(body);
        using var own = AuthTestHelpers.CreateBearerClient(Fixture, JsonNode.Parse(body)!["token"]!.GetValue<string>());

        (await own.PostAsJsonAsync("/api/v1/treatments", new[] { Treatment("Profile Switch", DateTime.UtcNow.AddDays(-6)) }))
            .StatusCode.Should().Be(expected);
    }

    [Fact]
    public async Task AnAppWithTheTherapyScopeToo_WritesASwitch()
    {
        using var app = await AppAsync(clamped: false, "treatments.readwrite therapy.readwrite");

        var response = await app.PostAsJsonAsync(
            "/api/v1/treatments", new[] { Treatment("Profile Switch", DateTime.UtcNow.AddDays(-5)) });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<HttpClient> AppAsync(bool clamped, string scope)
    {
        await using var conn = await OpenPostgresAsync();
        var name = $"Switch App {Guid.NewGuid():N}";
        // An app a clamped member approves inherits the clamp.
        var (subjectId, _) = clamped
            ? await AuthTestHelpers.SeedHistoryClampedSubjectAsync(conn, Fixture.TenantId, name)
            : await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name);
        using var member = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(member, scope: scope);
        var tokens = await AuthTestHelpers.ExecutePkceFlowAsync(member, clientId, scope: scope);
        return AuthTestHelpers.CreateBearerClient(Fixture, tokens.AccessToken);
    }

    private static async Task<string> AddOverTheSocketAsync(HttpClient client, JsonObject document)
    {
        var response = await client.PostAsJsonAsync("/api/v4/legacy-socket", new JsonObject
        {
            ["event"] = "dbAdd",
            ["authorized"] = true,
            ["message"] = new JsonObject { ["collection"] = "treatments", ["data"] = document },
        });
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<Guid> StoredBolusIdAsync(string legacyId)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await using var read = conn.CreateCommand();
        read.CommandText = "SELECT id FROM boluses WHERE legacy_id = @id";
        read.Parameters.AddWithValue("id", legacyId);
        return (Guid)(await read.ExecuteScalarAsync())!;
    }

    private async Task<string?> StoredActivationAsync(string legacyId)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(Fixture.TenantId);
        await using var read = conn.CreateCommand();
        read.CommandText = "SELECT row_to_json(a)::text FROM profile_activations a WHERE legacy_id = @id";
        read.Parameters.AddWithValue("id", legacyId);
        return (string?)await read.ExecuteScalarAsync();
    }

    private static async Task<List<JsonObject>> NotesAtAsync(HttpClient owner, DateTime at)
    {
        var served = await owner.GetStringAsync(
            $"/api/v1/treatments.json?count=50&find[eventType]=Note&find[created_at][$gte]={at.AddMinutes(-1):yyyy-MM-ddTHH:mm:ssZ}&find[created_at][$lte]={at.AddMinutes(1):yyyy-MM-ddTHH:mm:ssZ}");
        return [.. JsonNode.Parse(served)!.AsArray().Select(node => node!.AsObject())];
    }

    private static async Task<JsonObject> StoredSwitchAsync(HttpClient owner, DateTime at)
    {
        var mills = new DateTimeOffset(at).ToUnixTimeMilliseconds();
        var served = await owner.GetStringAsync(
            $"/api/v1/treatments.json?count=50&find[eventType]=Profile%20Switch&find[created_at][$gte]={at.AddMinutes(-1):yyyy-MM-ddTHH:mm:ssZ}&find[created_at][$lte]={at.AddMinutes(1):yyyy-MM-ddTHH:mm:ssZ}");
        return JsonNode.Parse(served)!.AsArray()
            .Select(node => node!.AsObject())
            .Single(treatment => treatment["mills"]!.GetValue<long>() == mills);
    }
}
